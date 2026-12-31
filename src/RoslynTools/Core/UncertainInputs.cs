using System.Globalization;
using System.IO.Enumeration;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace RoslynTools.Core;

/// <summary>
///     What a build file could use through paths that cannot be worked out without running MSBuild: the
///     folder that a path starts in, else every file with the name that it ends in, else everything.
/// </summary>
internal sealed partial class UncertainInputs
{
    private const string ProjectFolder = "$(MSBuildProjectDirectory)";
    private const string ThisFileFolder = "$(MSBuildThisFileDirectory)";
    private const string ParentFolder = "..";

    private static readonly string[] UnknownValueStarts = ["$(", "@(", "%("];
    private static readonly string[] UnknownPartStarts = [.. UnknownValueStarts, "*", "?"];
    private static readonly char[] ExpressionCharacters = ['(', ')', '\''];
    private static readonly char[] UnknownExtensionCharacters = ['*', '?', ')', '('];
    private static readonly char[] Separators = ['/', '\\'];
    private static readonly string[] BinaryExtensions = [".dll", ".exe", ".winmd"];
    private static readonly string[] BinaryItems = ["Reference", "Analyzer", "Content", "None"];
    private static readonly string[] OutputFolderProperties =
        ["ArtifactsPath", "BaseOutputPath", "OutputPath", "OutDir"];

    /// <summary>Values that are always one folder name.</summary>
    private static readonly string[] FolderNameValues =
    [
        "$(Configuration)", "$(Platform)", "$(TargetFramework)", "$(RuntimeIdentifier)", "$(MSBuildProjectName)"
    ];
    private static readonly string[] SearchFolderProperties =
        ["ReferencePath", "AdditionalLibPaths", "AssemblySearchPaths"];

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

    /// <summary>Names with wildcards that match binaries and build files that can be used from any folder.</summary>
    internal HashSet<string> NamePatterns { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>True when any file could be used.</summary>
    internal bool IsAnything { get; private set; }

    /// <summary>True when build output goes to the artifacts folder beside the shared build file.</summary>
    internal bool UsesArtifactsFolder { get; private set; }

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
            {
                inputs.AddPaths(Attribute(element, "Include"), inputs.BinaryFolders, CouldBeBinary);
                inputs.AddPaths(Attribute(element, "HintPath"), inputs.BinaryFolders, static _ => true);
            }
            else if (IsNamed(element, "UseArtifactsOutput"))
                inputs.UsesArtifactsFolder = true;
            else if (OutputFolderProperties.Any(name => IsNamed(element, name)))
                inputs.AddBinaryFolder(element.Value);
            else if (SearchFolderProperties.Any(name => IsNamed(element, name)))
                inputs.AddSearchFolders(element);
        }

        return inputs;
    }

    private void AddPaths(string? declared, HashSet<string> folders, Func<string, bool> isRelevant)
    {
        foreach (var candidate in (declared ?? string.Empty).Split(
                     ';',
                     StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var written = ExpandKnownFolders(candidate);
            var path = Unescape(written);
            var unknown = UnknownPartStart(path);
            var name = path[(path.LastIndexOfAny(Separators) + 1)..];
            if (!isRelevant(name))
                continue;
            if (unknown < 0)
            {
                // A shared build file's relative path starts at each project that imports it, and a path
                // with escaped characters is not followed.
                if (name.Length > 0 && (path != written || (!_isProject && !Path.IsPathFullyQualified(path))))
                    FileNames.Add(name);
                continue;
            }

            if (name.Length > 0 && !IsUnknownName(name))
            {
                FileNames.Add(name);
                TryAddFolder(path[..unknown], folders);
                continue;
            }

            if (!CanLeaveFolder(path, unknown) && TryAddFolder(path[..unknown], folders))
                continue;
            if (name.Length > 0 && name.IndexOfAny(ExpressionCharacters) < 0)
                NamePatterns.Add(name);
            else
                IsAnything = true;
        }
    }

    private void AddSearchFolders(XElement property)
    {
        var previousValue = $"$({property.Name.LocalName})";
        foreach (var folder in property.Value.Split(';'))
        {
            if (!folder.Trim().Equals(previousValue, StringComparison.OrdinalIgnoreCase))
                AddBinaryFolder(folder);
        }
    }

    private void AddBinaryFolder(string declared)
    {
        var path = Unescape(ExpandKnownFolders(declared.Trim()));
        if (path.Length == 0)
            return;
        var unknown = UnknownPartStart(path);
        if ((unknown >= 0 && CanLeaveFolder(path, unknown)) || !TryAddFolder(unknown < 0 ? path + '/' : path[..unknown], BinaryFolders))
            IsAnything = true;
    }

    /// <summary>Wildcards stay below the folder that they start in, but a value can lead out of it.</summary>
    private static bool CanLeaveFolder(string path, int unknown)
    {
        var rest = FolderNameValues.Aggregate(
            path[unknown..],
            static (text, value) => text.Replace(value, string.Empty, StringComparison.OrdinalIgnoreCase));
        return path.IndexOf(ParentFolder, unknown, StringComparison.Ordinal) >= 0
               || UnknownValueStarts.Any(start => rest.Contains(start, StringComparison.Ordinal));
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
        || (IsUnknownName(name)
            && (Path.GetExtension(name).Length == 0
                || Path.GetExtension(name).IndexOfAny(UnknownExtensionCharacters) >= 0));

    /// <summary>The end of a function call is no file name.</summary>
    private static bool IsUnknownName(string name) =>
        UnknownPartStart(name) >= 0 || name.IndexOfAny(ExpressionCharacters) >= 0;

    internal static bool MatchesAny(string path, IReadOnlyCollection<string> namePatterns) =>
        namePatterns.Any(pattern => FileSystemName.MatchesSimpleExpression(pattern, Path.GetFileName(path)));

    private static string Unescape(string path) => EscapedCharacter().Replace(
        path,
        static match => ((char)int.Parse(match.ValueSpan[1..], NumberStyles.HexNumber, CultureInfo.InvariantCulture))
            .ToString());

    [GeneratedRegex("%[0-9A-Fa-f]{2}")]
    private static partial Regex EscapedCharacter();

    private static string? Attribute(XElement element, string name) => element.Attributes()
        .FirstOrDefault(attribute => attribute.Name.LocalName.Equals(name, StringComparison.OrdinalIgnoreCase))
        ?.Value;

    private static bool IsNamed(XElement element, string name) =>
        element.Name.LocalName.Equals(name, StringComparison.OrdinalIgnoreCase);
}
