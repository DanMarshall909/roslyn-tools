using System.Text.RegularExpressions;

using Microsoft.Build.Construction;
using Microsoft.Build.Evaluation;

namespace RoslynTools.Core;

/// <summary>
///     Finds projects that read what an earlier build wrote, and projects that write where another one
///     reads its source. A build then compiles something that depends on what was built before.
/// </summary>
internal sealed partial class BuildOutputUse
{
    private const string SourceExtension = ".cs";

    private static readonly StringComparison PathComparison = OperatingSystem.IsWindows()
        ? StringComparison.OrdinalIgnoreCase
        : StringComparison.Ordinal;

    private static readonly string[] OutputProperties =
        ["BaseIntermediateOutputPath", "IntermediateOutputPath", "BaseOutputPath", "OutputPath", "OutDir", "ArtifactsPath"];

    private static readonly HashSet<string> CompilerItems = new(StringComparer.OrdinalIgnoreCase)
    {
        "Compile", "AdditionalFiles", "Analyzer", "EditorConfigFiles", "EmbeddedResource"
    };

    private readonly List<(string Folder, string[] OutputFolders, HashSet<string> Sources)> _projects = [];
    private readonly HashSet<(string File, string Destination)> _copiedSource = [];
    private readonly HashSet<string> _outputFolders = new(StringComparer.FromComparison(PathComparison));

    /// <summary>Records one real evaluation, and gives the first file in it that reads build output.</summary>
    /// <param name="evaluated">The project as a real build evaluates it.</param>
    /// <param name="files">The build files that are not part of the SDK or written by the restore.</param>
    internal (string Path, string Reason)? Observe(Project evaluated, IReadOnlyCollection<ProjectRootElement> files)
    {
        var projectFolder = Path.GetFullPath(evaluated.DirectoryPath);
        // An output folder that holds the project itself would make every source file look like output.
        var outputFolders = OutputProperties.Select(evaluated.GetPropertyValue)
            .Where(folder => folder.Length > 0)
            .Select(folder => FullPath(folder, projectFolder))
            .Where(folder => !IsWithin(projectFolder, folder))
            .Distinct()
            .ToArray();
        _projects.Add((projectFolder, outputFolders, evaluated.GetItems("Compile")
            .Select(item => FullPath(item.EvaluatedInclude, projectFolder))
            .ToHashSet(StringComparer.FromComparison(PathComparison))));
        if (evaluated.GetPropertyValue("OutDir") is { Length: > 0 } outputFolder)
            _outputFolders.Add(FullPath(outputFolder, projectFolder));
        foreach (var item in evaluated.Items.Where(IsCopiedSource))
        {
            // The SDK adds the source files, and the project then says what to do with one.
            var origin = files.Contains(item.Xml.ContainingProject) ? item.Xml.ContainingProject : evaluated.Xml;
            _copiedSource.Add((Path.GetFullPath(origin.FullPath), DestinationOf(item, projectFolder)));
        }

        return FindRead(evaluated, files, outputFolders);
    }

    /// <summary>Lists the files that copy source to where a project compiles it. Call it after the last project.</summary>
    internal IEnumerable<string> FilesThatReplaceSource() => _copiedSource
        .Where(copy => _outputFolders
            .Select(folder => FullPath(copy.Destination, folder))
            .Any(destination => _projects.Any(project => project.Sources.Contains(destination))
                                || IsAmongSource(destination)))
        .Select(copy => copy.File)
        .Distinct();

    // A project can hold the folders of others, so the nearest one says whether this is its output.
    private bool IsAmongSource(string destination)
    {
        var nearest = _projects.Where(project => IsWithin(destination, project.Folder))
            .GroupBy(project => project.Folder.Length)
            .MaxBy(projects => projects.Key);
        return nearest?.Any(project => project.OutputFolders.Any(folder => IsWithin(destination, folder))) == false;
    }

    private static (string, string)? FindRead(
        Project evaluated, IEnumerable<ProjectRootElement> files, string[] outputFolders)
    {
        foreach (var file in files)
        {
            foreach (var element in file.AllChildren.Where(element => !IsInTarget(element)))
            {
                var baseFolder = element is ProjectImportElement ? file.DirectoryPath : evaluated.DirectoryPath;
                // MSBuild gives null for an element that cannot have a condition, such as Otherwise.
                var tested = ExistsRegex().Matches(element.Condition ?? "").Select(match => match.Groups["path"].Value);
                if (tested.Any(path => IsOutput(path, baseFolder)))
                    return (Path.GetFullPath(file.FullPath), "it tests whether an earlier build left a file");
                if (element is ProjectItemElement item
                    && CompilerItems.Contains(item.ItemType)
                    && item.Include.Split(';').Any(path => IsOutput(path, baseFolder)))
                    return (Path.GetFullPath(file.FullPath), $"its '{item.ItemType}' items come from build output");
            }
        }

        return null;

        // A property function is never reusable, so it is judged elsewhere.
        bool IsOutput(string text, string folder)
        {
            if (string.IsNullOrWhiteSpace(text) || text.Contains("$([", StringComparison.Ordinal))
                return false;

            var path = evaluated.ExpandString(text).Trim();
            var wildcard = path.IndexOfAny(['*', '?']);
            if (wildcard >= 0)
                path = path[..wildcard];
            if (path.Length == 0 || path.IndexOfAny(Path.GetInvalidPathChars()) >= 0)
                return false;

            var fullPath = FullPath(path, folder);
            return !IsRestoreResult(evaluated, fullPath)
                   && outputFolders.Any(output => IsWithin(fullPath, output));
        }
    }

    // A real build restores first, so what the restore writes is there in both.
    private static bool IsRestoreResult(Project evaluated, string path) =>
        path.Equals(
            FullPath(evaluated.GetPropertyValue("ProjectAssetsFile"), evaluated.DirectoryPath), PathComparison)
        || Path.GetFileName(path).StartsWith($"{Path.GetFileName(evaluated.FullPath)}.nuget.", PathComparison);

    private static bool IsInTarget(ProjectElement element) =>
        element is ProjectTargetElement || element.AllParents.Any(parent => parent is ProjectTargetElement);

    private static bool IsCopiedSource(ProjectItem item) =>
        item.GetMetadataValue("CopyToOutputDirectory") is { Length: > 0 } copies
        && !copies.Equals("Never", StringComparison.OrdinalIgnoreCase)
        && Path.GetExtension(item.EvaluatedInclude).Equals(SourceExtension, StringComparison.OrdinalIgnoreCase);

    private static string DestinationOf(ProjectItem item, string projectFolder)
    {
        foreach (var name in new[] { "TargetPath", "Link" })
        {
            if (item.GetMetadataValue(name) is { Length: > 0 } destination)
                return destination;
        }

        var path = FullPath(item.EvaluatedInclude, projectFolder);
        return IsWithin(path, projectFolder) ? Path.GetRelativePath(projectFolder, path) : Path.GetFileName(path);
    }

    // MSBuild leaves the backslashes in many evaluated values on every operating system.
    private static string FullPath(string path, string folder) =>
        Path.GetFullPath(path.Replace('\\', Path.DirectorySeparatorChar), folder);

    private static bool IsWithin(string path, string folder)
    {
        var relative = Path.GetRelativePath(folder, path);
        return !Path.IsPathRooted(relative)
               && !relative.Equals("..", StringComparison.Ordinal)
               && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal);
    }

    [GeneratedRegex(@"\bExists\s*\(\s*(?:'(?<path>[^']*)'|(?<path>\$\([^)]*\)))", RegexOptions.IgnoreCase)]
    private static partial Regex ExistsRegex();
}
