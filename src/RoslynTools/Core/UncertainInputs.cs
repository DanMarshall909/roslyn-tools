using System.Xml.Linq;

namespace RoslynTools.Core;

/// <summary>
///     What a build file could use through paths that cannot be worked out without running MSBuild: the
///     folder that a path starts in, else every file with the name that it ends in, else everything.
/// </summary>
internal sealed class UncertainInputs
{
    private const string ProjectFolder = "$(MSBuildProjectDirectory)";
    private const string ThisFileFolder = "$(MSBuildThisFileDirectory)";
    private const string ArtifactsFolderName = "artifacts";

    private static readonly string[] UnknownPartStarts = ["$(", "@(", "%(", "*", "?"];
    private static readonly char[] UnknownExtensionCharacters = ['*', '?', ')', '('];
    private static readonly char[] Separators = ['/', '\\'];
    private static readonly string[] BinaryExtensions = [".dll", ".exe", ".winmd"];
    private static readonly string[] BinaryItems = ["Reference", "Analyzer", "Content", "None"];
    private static readonly string[] OutputFolderProperties =
        ["ArtifactsPath", "BaseOutputPath", "OutputPath", "OutDir"];

    private readonly string _directory;
    private readonly bool _isProject;

    private UncertainInputs(string directory, bool isProject)
    {
        _directory = directory;
        _isProject = isProject;
    }

    internal static UncertainInputs None { get; } = new(string.Empty, isProject: false);

    /// <summary>Folders whose binaries can be used.</summary>
    internal HashSet<string> BinaryFolders { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Folders whose build files can be used.</summary>
    internal HashSet<string> BuildFileFolders { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Names of binaries and build files that can be used from any folder.</summary>
    internal HashSet<string> FileNames { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>True when any file could be used.</summary>
    internal bool IsAnything { get; private set; }

    internal static UncertainInputs Read(XDocument buildFile, string directory, bool isProject)
    {
        var inputs = new UncertainInputs(directory, isProject);
        foreach (var element in buildFile.Descendants())
        {
            if (IsNamed(element, "Import"))
                inputs.AddPaths(Attribute(element, "Project"), inputs.BuildFileFolders, static _ => true);
            else if (IsNamed(element, "ProjectReference"))
                inputs.AddPaths(Attribute(element, "Include"), inputs.BuildFileFolders, static _ => true);
            else if (IsNamed(element, "HintPath"))
                inputs.AddPaths(element.Value, inputs.BinaryFolders, static _ => true);
            else if (BinaryItems.Any(name => IsNamed(element, name)))
                inputs.AddPaths(Attribute(element, "Include"), inputs.BinaryFolders, CouldBeBinary);
            else if (IsNamed(element, "UseArtifactsOutput"))
                inputs.BinaryFolders.Add(Path.Combine(directory, ArtifactsFolderName));
            else if (OutputFolderProperties.Any(name => IsNamed(element, name)))
                inputs.AddOutputFolder(element.Value);
        }

        return inputs;
    }

    private void AddPaths(string? declared, HashSet<string> folders, Func<string, bool> isRelevant)
    {
        foreach (var candidate in (declared ?? string.Empty).Split(
                     ';',
                     StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var path = ExpandKnownFolders(candidate);
            var unknown = UnknownPartStart(path);
            var name = path[(path.LastIndexOfAny(Separators) + 1)..];
            if (!isRelevant(name))
                continue;
            if (unknown < 0)
            {
                // A shared build file's relative path starts at each project that imports it.
                if (name.Length > 0 && !_isProject && !Path.IsPathFullyQualified(path))
                    FileNames.Add(name);
                continue;
            }

            var isNameKnown = UnknownPartStart(name) < 0 && name.Length > 0;
            if (isNameKnown)
                FileNames.Add(name);
            if (!TryAddFolder(path[..unknown], folders) && !isNameKnown)
                IsAnything = true;
        }
    }

    private void AddOutputFolder(string declared)
    {
        var path = ExpandKnownFolders(declared.Trim());
        if (path.Length == 0)
            return;
        var unknown = UnknownPartStart(path);
        if (!TryAddFolder(unknown < 0 ? path + '/' : path[..unknown], BinaryFolders))
            IsAnything = true;
    }

    /// <summary>Adds the folder that the known start of a path lies in, when there is one.</summary>
    private bool TryAddFolder(string knownStart, HashSet<string> folders)
    {
        var folder = knownStart[..(knownStart.LastIndexOfAny(Separators) + 1)]
            .Replace('\\', Path.DirectorySeparatorChar);
        if (!Path.IsPathFullyQualified(folder) && !_isProject)
            return false;

        // The value of an unknown first part can be a full path.
        if (knownStart.Length == 0)
            return false;
        folders.Add(Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder, _directory)));
        return true;
    }

    private string ExpandKnownFolders(string path)
    {
        var expanded = path.Replace(
            ThisFileFolder,
            _directory + Path.DirectorySeparatorChar,
            StringComparison.OrdinalIgnoreCase);
        return _isProject
            ? expanded.Replace(ProjectFolder, _directory, StringComparison.OrdinalIgnoreCase)
            : expanded;
    }

    private static int UnknownPartStart(string path) => UnknownPartStarts
        .Select(start => path.IndexOf(start, StringComparison.Ordinal))
        .Where(index => index >= 0)
        .DefaultIfEmpty(-1)
        .Min();

    private static bool CouldBeBinary(string name) =>
        BinaryExtensions.Contains(Path.GetExtension(name), StringComparer.OrdinalIgnoreCase)
        || (UnknownPartStart(name) >= 0
            && (Path.GetExtension(name).Length == 0
                || Path.GetExtension(name).IndexOfAny(UnknownExtensionCharacters) >= 0));

    private static string? Attribute(XElement element, string name) => element.Attributes()
        .FirstOrDefault(attribute => attribute.Name.LocalName.Equals(name, StringComparison.OrdinalIgnoreCase))
        ?.Value;

    private static bool IsNamed(XElement element, string name) =>
        element.Name.LocalName.Equals(name, StringComparison.OrdinalIgnoreCase);
}
