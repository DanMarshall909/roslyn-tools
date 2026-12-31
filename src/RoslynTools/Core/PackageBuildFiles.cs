using System.Text.Json;
using System.Xml;
using System.Xml.Linq;

using Microsoft.Build.Construction;
using Microsoft.Build.Evaluation;

namespace RoslynTools.Core;

/// <summary>
///     Decides whether a real build may compile something other than what was loaded.
///
///     A known cause keeps any workspace partial. Build files that restored packages add are judged more
///     strictly, because nobody chose them for this project. A capture that names nothing but NuGet's
///     generated files and files inside restored packages is accepted as complete only when every
///     evaluated file outside the SDK is inert, and anything this class does not recognise is a doubt.
///     See docs/adr/0111-package-build-files-and-completeness.md.
/// </summary>
internal sealed class PackageBuildFiles
{
    private static readonly StringComparer PathComparer = OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase
        : StringComparer.Ordinal;

    // MSBuild imports every file in folders of these names, so a machine can add its own beside the SDK's.
    private static readonly string[] ExtensionFolders = ["ImportBefore", "ImportAfter"];

    // MSBuild also imports files with these names when they exist. The SDK has none.
    private static readonly string[] CustomFilePrefixes = ["Custom.Before.", "Custom.After."];

    private static readonly string[] ShippedExtensions =
    [
        "Microsoft.NET.Build.Extensions.targets", "Microsoft.TestPlatform.CrossTargeting.targets",
        "Microsoft.TestPlatform.ImportAfter.targets"
    ];

    private static readonly string[] BuildFolders = ["build", "buildMultiTargeting", "buildTransitive"];

    private readonly HashSet<string> _packageDirectories = new(PathComparer);
    private readonly HashSet<string> _generatedFiles = new(PathComparer);
    private readonly Dictionary<string, HashSet<string>> _sdkWords = new(PathComparer);
    private readonly SortedDictionary<string, string> _causes = new(PathComparer);
    private readonly SortedDictionary<string, string> _doubts = new(PathComparer);
    private readonly BuildOutputUse _buildOutput = new();

    /// <summary>The warnings about vulnerable packages in the restore results that were read.</summary>
    internal NuGetAudit Audit { get; } = new();

    /// <summary>The files known to make a real build differ from a load, each with the reason.</summary>
    internal IReadOnlyDictionary<string, string> Causes => _causes;

    /// <summary>The files that keep a workspace with package build files partial, each with the reason.</summary>
    internal IReadOnlyDictionary<string, string> Doubts => _causes
        .Concat(_doubts.Where(doubt => !_causes.ContainsKey(doubt.Key)))
        .ToDictionary(PathComparer);

    /// <summary>
    ///     Records the build files one evaluation used. Call it after those files have been hashed as
    ///     required inputs, so a later change to a file read here is noticed.
    /// </summary>
    /// <param name="evaluated">The project as a real build evaluates it.</param>
    /// <param name="loaded">The same project as the load evaluates it.</param>
    internal void Observe(Project evaluated, Project? loaded = null)
    {
        var packageDirectories = ReadPackageDirectories(evaluated);
        _packageDirectories.UnionWith(packageDirectories);
        var sdkRoot = FindSdkRoot(evaluated);
        var sdkFiles = new List<ProjectRootElement>();
        var otherFiles = new Dictionary<string, XDocument>(PathComparer);
        var projectPath = Path.GetFullPath(evaluated.FullPath);
        bool IsSdkFile(string path) => !PathComparer.Equals(path, projectPath)
                                       && IsWithin(path, sdkRoot)
                                       && !packageDirectories.Any(directory => IsWithin(path, directory));

        var files = evaluated.Imports.Select(import => import.ImportedProject)
            .Append(evaluated.Xml)
            .Where(file => !string.IsNullOrWhiteSpace(file.FullPath))
            .DistinctBy(file => Path.GetFullPath(file.FullPath), PathComparer)
            .ToArray();
        foreach (var file in files)
        {
            var path = Path.GetFullPath(file.FullPath);
            if (IsSdkFile(path))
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
            if (!IsPackageBuildFile(path) && inertness.FindTargetDoubt(path) is { } cause)
                _causes.TryAdd(path, cause);
            if (inertness.FindDoubt(path) is { } doubt)
                _doubts.TryAdd(path, doubt);
        }

        if (loaded is not null)
        {
            foreach (var (path, reason) in EvaluationComparison.Differences(evaluated, loaded, CachedIsSdkFile()))
                _causes.TryAdd(path, reason);
        }

        // A post-build event can write source for a project that is built later.
        if (evaluated.GetPropertyValue("PreBuildEvent").Trim().Length > 0
            || evaluated.GetPropertyValue("PostBuildEvent").Trim().Length > 0)
            _causes.TryAdd(projectPath, "a build event runs a command");
        if (RealBuildSettings.BuildsReferencesDifferently(evaluated))
            _causes.TryAdd(projectPath, "it builds a referenced project with other properties or targets");
        if (RealBuildSettings.RemovesReferenceProperties(evaluated))
            _doubts.TryAdd(projectPath, "it keeps properties from a referenced project");
        var projectFiles = files.Where(file => Path.GetFullPath(file.FullPath) is var path
                                               && !IsSdkFile(path) && !_generatedFiles.Contains(path))
            .ToArray();
        if (_buildOutput.Observe(evaluated, projectFiles) is { } use)
            _causes.TryAdd(use.Path, use.Reason);
        ObserveResponseFiles(evaluated.DirectoryPath);
        AddResponseFileCause(RealBuildSettings.FindFolderResponseFile(FindToolsPath(evaluated)));

        // The comparison asks about the same few files for every property.
        Func<string, bool> CachedIsSdkFile()
        {
            var known = new Dictionary<string, bool>(PathComparer);
            return path => known.TryGetValue(path, out var isSdk) ? isSdk : known[path] = IsSdkFile(path);
        }
    }

    /// <summary>Records what only shows when every project is known. Call it after the last project.</summary>
    internal void Finish()
    {
        foreach (var path in _buildOutput.FilesThatReplaceSource())
            _causes.TryAdd(path, "it copies a file over the source of a project");
    }

    /// <summary>Records what the solution makes a real build do differently from a load.</summary>
    internal void ObserveSolution(SolutionBuild solution)
    {
        ObserveResponseFiles(Path.GetDirectoryName(solution.SolutionPath)!);
        if (!solution.IsReadable)
            _causes.TryAdd(solution.SolutionPath, "the solution could not be read");
        if (solution.ChangesConfiguration)
            _causes.TryAdd(solution.SolutionPath, "it builds a project with another configuration or platform");
        foreach (var path in RealBuildSettings.FindSolutionBuildFiles(solution.SolutionPath))
            _causes.TryAdd(path, "it changes how the solution is built");
    }

    private void ObserveResponseFiles(string directory)
    {
        AddResponseFileCause(RealBuildSettings.FindFolderResponseFile(directory));
        AddResponseFileCause(RealBuildSettings.FindInheritedResponseFile(directory));
    }

    private void AddResponseFileCause(string? path)
    {
        if (path is not null)
            _causes.TryAdd(path, "it passes options to a real build");
    }

    /// <summary>
    ///     True when no cause is known and a capture may be cached, or when all that prevents caching is
    ///     where the output goes and build files that packages added and that cannot change what was loaded.
    /// </summary>
    internal bool AllowCompleteness(WorkspaceInputFingerprintResult capture) =>
        _causes.Count == 0
        && (capture.Reusable
            || (!capture.HasUnattributedReuseBlocker
                && _doubts.Count == 0
                && capture.NonReusableBuildInputPaths is { Count: > 0 }
                && capture.NonReusableBuildInputPaths.All(path =>
                    IsPackageBuildFile(path) || capture.OutputLayoutPaths?.Contains(path) == true)));

    /// <summary>True when the doubts are the only reason these captures were not accepted.</summary>
    internal bool Explains(IReadOnlyCollection<WorkspaceInputFingerprintResult> captures) =>
        Doubts.Count > 0
        && captures.All(capture => !capture.HasUnattributedReuseBlocker)
        && captures.SelectMany(capture => capture.NonReusableBuildInputPaths ?? [])
            .All(path => IsPackageBuildFile(path) || Doubts.ContainsKey(Path.GetFullPath(path)));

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
            Audit.Observe(evaluated, document.RootElement);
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
            _causes.TryAdd(Path.GetFullPath(evaluated.FullPath), "its references changed since the last restore");

        var imports = evaluated.Imports.Select(import => Path.GetFullPath(import.ImportedProject.FullPath))
            .ToHashSet(PathComparer);
        foreach (var (package, file) in RestoreResultAgreement.ExpectedImports(evaluated, restored))
        {
            if (!directories.TryGetValue(package, out var directory))
                continue;

            var path = Path.GetFullPath(file, directory);
            if (!imports.Contains(path))
                _causes.TryAdd(path, "the project does not import this restored build file");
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

    internal static string FindSdkRoot(Project evaluated)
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

    /// <summary>False for a file that was added to a folder of the SDK that MSBuild imports as a whole.</summary>
    internal static bool IsShippedWithSdk(string path) =>
        !CustomFilePrefixes.Any(prefix => Path.GetFileName(path).StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        && (Path.GetFileName(Path.GetDirectoryName(path)) is not { } folder
            || !ExtensionFolders.Contains(folder, StringComparer.OrdinalIgnoreCase)
            || ShippedExtensions.Contains(Path.GetFileName(path), StringComparer.OrdinalIgnoreCase));

    /// <summary>Finds the files that were added to the SDK's extension folders, and what those files import.</summary>
    internal static HashSet<string> FindAddedToSdk(IEnumerable<(string Importer, string Imported)> imports)
    {
        var importsOf = imports.ToLookup(import => import.Importer, import => import.Imported, PathComparer);
        var pending = new Queue<string>(importsOf.SelectMany(files => files).Where(path => !IsShippedWithSdk(path)));
        var added = new HashSet<string>(PathComparer);
        while (pending.TryDequeue(out var path))
        {
            if (!added.Add(path))
                continue;
            foreach (var imported in importsOf[path])
                pending.Enqueue(imported);
        }

        return added;
    }

    /// <summary>Gives a path the separators of this system. Build files may use a backslash on every system.</summary>
    internal static string WithSystemSeparators(string path) =>
        OperatingSystem.IsWindows() ? path : path.Replace('\\', Path.DirectorySeparatorChar);

    internal static bool IsWithin(string path, string directory)
    {
        var relative = Path.GetRelativePath(directory, path);
        return !Path.IsPathRooted(relative)
               && !relative.Equals("..", StringComparison.Ordinal)
               && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal);
    }
}
