using System.Text.Json;
using System.Xml;
using System.Xml.Linq;

using Microsoft.Build.Construction;
using Microsoft.Build.Evaluation;

namespace RoslynTools.Core;

/// <summary>
///     Decides whether the build files that restored packages add to a project can be the reason a
///     loaded workspace is wrong, or only a reason not to reuse it later.
///
///     A capture that names nothing but NuGet's generated files and files inside restored packages
///     is accepted as complete when every evaluated file outside the SDK is inert: nothing in it can
///     make a real build compile something the design-time load did not see. Anything this class does
///     not recognise is a doubt. See docs/adr/0111-package-build-files-and-completeness.md.
/// </summary>
internal sealed class PackageBuildFiles
{
    private static readonly StringComparer PathComparer = OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase
        : StringComparer.Ordinal;

    private static readonly string[] BuildFolders = ["build", "buildMultiTargeting", "buildTransitive"];

    private readonly HashSet<string> _packageDirectories = new(PathComparer);
    private readonly HashSet<string> _generatedFiles = new(PathComparer);
    private readonly Dictionary<string, HashSet<string>> _sdkWords = new(PathComparer);
    private readonly SortedDictionary<string, string> _doubts = new(PathComparer);

    /// <summary>The files that keep the workspace partial, each with the reason.</summary>
    internal IReadOnlyDictionary<string, string> Doubts => _doubts;

    /// <summary>
    ///     Records the build files one evaluation used. Call it after those files have been hashed as
    ///     required inputs, so a later change to a file read here is noticed.
    /// </summary>
    internal void Observe(Project evaluated)
    {
        var packageDirectories = ReadPackageDirectories(evaluated);
        _packageDirectories.UnionWith(packageDirectories);
        var sdkRoot = FindSdkRoot(evaluated);
        var sdkFiles = new List<ProjectRootElement>();
        var otherFiles = new Dictionary<string, XDocument>(PathComparer);
        foreach (var file in evaluated.Imports.Select(import => import.ImportedProject)
                     .Append(evaluated.Xml)
                     .Where(file => !string.IsNullOrWhiteSpace(file.FullPath))
                     .DistinctBy(file => Path.GetFullPath(file.FullPath), PathComparer))
        {
            var path = Path.GetFullPath(file.FullPath);
            if (file != evaluated.Xml
                && IsWithin(path, sdkRoot)
                && !packageDirectories.Any(directory => IsWithin(path, directory)))
            {
                sdkFiles.Add(file);
                continue;
            }

            if (TryRead(path) is { } document)
                otherFiles.Add(path, document);
        }

        foreach (var path in otherFiles.Keys.Where(path => IsGeneratedByNuGet(path, evaluated)))
        {
            _generatedFiles.Add(path);
            if (otherFiles[path].Descendants().Any(element => BuildFileInertness.HasName(element, "Target")))
                _doubts.TryAdd(path, "a file NuGet generates contains a target");
        }

        var inertness = new BuildFileInertness(
            evaluated,
            sdkFiles,
            otherFiles,
            _sdkWords);
        foreach (var path in otherFiles.Keys)
        {
            if (inertness.FindDoubt(path) is { } doubt)
                _doubts.TryAdd(path, doubt);
        }

        var projectPath = Path.GetFullPath(evaluated.FullPath);
        // A post-build event can write source for a project that is built later.
        if (evaluated.GetPropertyValue("PreBuildEvent").Trim().Length > 0
            || evaluated.GetPropertyValue("PostBuildEvent").Trim().Length > 0)
            _doubts.TryAdd(projectPath, "a build event runs a command");
        if (RealBuildSettings.BuildsReferencesDifferently(evaluated))
            _doubts.TryAdd(projectPath, "it builds a referenced project with other properties or targets");
        ObserveResponseFiles(evaluated.DirectoryPath);
        AddResponseFileDoubt(RealBuildSettings.FindFolderResponseFile(FindToolsPath(evaluated)));
    }

    /// <summary>Records what the solution makes a real build do differently from a load.</summary>
    internal void ObserveSolution(string solutionPath, string configuration)
    {
        var fullPath = Path.GetFullPath(solutionPath);
        ObserveResponseFiles(Path.GetDirectoryName(fullPath)!);
        try
        {
            if (RealBuildSettings.MapsConfiguration(fullPath, configuration))
                _doubts.TryAdd(fullPath, "it builds a project with another configuration or platform");
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or XmlException)
        {
            _doubts.TryAdd(fullPath, "the solution could not be read");
        }
    }

    private void ObserveResponseFiles(string directory)
    {
        AddResponseFileDoubt(RealBuildSettings.FindFolderResponseFile(directory));
        AddResponseFileDoubt(RealBuildSettings.FindInheritedResponseFile(directory));
    }

    private void AddResponseFileDoubt(string? path)
    {
        if (path is not null)
            _doubts.TryAdd(path, "it passes options to a real build");
    }

    /// <summary>
    ///     True when a capture may be cached, or when all that prevents it is build files that
    ///     packages added and that cannot change what was loaded.
    /// </summary>
    internal bool AllowCompleteness(WorkspaceInputFingerprintResult capture) =>
        capture.Reusable
        || (!capture.HasUnattributedReuseBlocker
            && _doubts.Count == 0
            && capture.NonReusableBuildInputPaths is { Count: > 0 }
            && capture.NonReusableBuildInputPaths.All(IsPackageBuildFile));

    /// <summary>True when the doubts are the only reason these captures were not accepted.</summary>
    internal bool Explains(IReadOnlyCollection<WorkspaceInputFingerprintResult> captures) =>
        _doubts.Count > 0
        && captures.All(capture => !capture.HasUnattributedReuseBlocker)
        && captures.SelectMany(capture => capture.NonReusableBuildInputPaths ?? [])
            .All(path => IsPackageBuildFile(path) || _doubts.ContainsKey(Path.GetFullPath(path)));

    private bool IsPackageBuildFile(string path)
    {
        var fullPath = Path.GetFullPath(path);
        return _generatedFiles.Contains(fullPath)
               || _packageDirectories.Any(directory => IsWithin(fullPath, directory));
    }

    private static bool IsGeneratedByNuGet(string path, Project evaluated)
    {
        var folder = Path.GetFullPath(evaluated.GetPropertyValue("MSBuildProjectExtensionsPath"), evaluated.DirectoryPath);
        var name = Path.GetFileName(evaluated.FullPath);
        return PathComparer.Equals(path, Path.Combine(folder, $"{name}.nuget.g.props"))
               || PathComparer.Equals(path, Path.Combine(folder, $"{name}.nuget.g.targets"));
    }

    private XDocument? TryRead(string path)
    {
        try
        {
            using var stream = File.OpenRead(path);
            using var reader = XmlReader.Create(stream, new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null
            });
            return XDocument.Load(reader);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or XmlException)
        {
            _doubts.TryAdd(path, "the file could not be read");
            return null;
        }
    }

    private HashSet<string> ReadPackageDirectories(Project evaluated)
    {
        var directories = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var assetsPath = evaluated.GetPropertyValue("ProjectAssetsFile");
        if (string.IsNullOrWhiteSpace(assetsPath))
            assetsPath = Path.Combine(evaluated.GetPropertyValue("MSBuildProjectExtensionsPath"), "project.assets.json");
        assetsPath = Path.GetFullPath(assetsPath, evaluated.DirectoryPath);
        try
        {
            using var stream = File.OpenRead(assetsPath);
            using var document = JsonDocument.Parse(stream);
            var roots = document.RootElement.GetProperty("packageFolders").EnumerateObject()
                .Select(folder => Path.GetFullPath(folder.Name))
                .ToArray();
            foreach (var library in document.RootElement.GetProperty("libraries").EnumerateObject())
            {
                if (library.Value.GetProperty("type").GetString() != "package")
                    continue;

                var relativePath = library.Value.GetProperty("path").GetString()!;
                var candidates = roots.Select(root => Path.GetFullPath(relativePath, root)).ToArray();
                var directory = candidates.FirstOrDefault(Directory.Exists);
                if (directory is null)
                {
                    _doubts.TryAdd(candidates.FirstOrDefault() ?? relativePath, "the restored package is missing");
                    continue;
                }

                directories.Add(library.Name, directory);
                AddMissingBuildFiles(library.Value, directory);
            }

            AddRestoreDoubts(evaluated, document.RootElement, directories);
        }
        catch (Exception exception) when (exception is IOException
                                               or UnauthorizedAccessException
                                               or JsonException
                                               or KeyNotFoundException
                                               or InvalidOperationException
                                               or ArgumentException)
        {
            _doubts.TryAdd(assetsPath, "the restore result could not be read");
        }

        return directories.Values.ToHashSet(PathComparer);
    }

    private void AddRestoreDoubts(Project evaluated, JsonElement restored, Dictionary<string, string> directories)
    {
        // The outer build of a project with several target frameworks declares nothing of its own.
        if (evaluated.GetPropertyValue("TargetFramework").Length > 0
            && !RestoreResultAgreement.MatchesDeclarations(evaluated, restored))
            _doubts.TryAdd(Path.GetFullPath(evaluated.FullPath), "its references changed since the last restore");

        var imports = evaluated.Imports.Select(import => Path.GetFullPath(import.ImportedProject.FullPath))
            .ToHashSet(PathComparer);
        foreach (var (package, file) in RestoreResultAgreement.ExpectedImports(evaluated, restored))
        {
            if (!directories.TryGetValue(package, out var directory))
                continue;

            var path = Path.GetFullPath(file, directory);
            if (!imports.Contains(path))
                _doubts.TryAdd(path, "the project does not import this restored build file");
        }
    }

    // MSBuild skips a package import whose file is gone, so only the restore result shows the gap.
    private void AddMissingBuildFiles(JsonElement library, string directory)
    {
        foreach (var file in library.GetProperty("files").EnumerateArray().Select(file => file.GetString()!))
        {
            if (!BuildFolders.Contains(file.Split('/')[0], StringComparer.OrdinalIgnoreCase))
                continue;

            var path = Path.GetFullPath(file, directory);
            if (!File.Exists(path))
                _doubts.TryAdd(path, "a build file of a restored package is missing");
        }
    }

    private static string FindSdkRoot(Project evaluated)
    {
        var toolsPath = FindToolsPath(evaluated);
        var sdkFolder = Path.GetDirectoryName(toolsPath);
        return sdkFolder is not null
               && Path.GetFileName(sdkFolder).Equals("sdk", StringComparison.OrdinalIgnoreCase)
               && Path.GetDirectoryName(sdkFolder) is { } dotnetRoot
            ? dotnetRoot
            : toolsPath;
    }

    // Taken from the toolset, because a project can assign the properties that name the SDK.
    private static string FindToolsPath(Project evaluated) => Path.TrimEndingDirectorySeparator(
        Path.GetFullPath(evaluated.ProjectCollection.GetToolset(evaluated.ToolsVersion).ToolsPath));

    private static bool IsWithin(string path, string directory)
    {
        var relative = Path.GetRelativePath(directory, path);
        return !Path.IsPathRooted(relative)
               && !relative.Equals("..", StringComparison.Ordinal)
               && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal);
    }
}
