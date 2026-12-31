using System.Xml;
using System.Xml.Linq;

using Microsoft.Build.Evaluation;

namespace RoslynTools.Core;

/// <summary>
///     Finds settings that a real build applies from outside the project and that a load does not:
///     response files, the solution's own build files and how references are built.
/// </summary>
internal static class RealBuildSettings
{
    private const string InheritedResponseFileName = "Directory.Build.rsp";
    private const string FolderResponseFileName = "MSBuild.rsp";

    private static readonly string[] SharedSolutionFiles = ["Directory.Solution.props", "Directory.Solution.targets"];

    private static readonly HashSet<string> PassedToProjects =
        new(["Configuration", "Platform"], StringComparer.OrdinalIgnoreCase);

    // Targets names what a real build runs in the reference. A load asks only for the output path.
    private static readonly string[] ReferenceProperties =
        ["Targets", "AdditionalProperties", "Properties", "SetConfiguration", "SetPlatform"];

    private static readonly string[] RemovedReferenceProperties = ["UndefineProperties", "GlobalPropertiesToRemove"];

    // Options that decide how a build runs and what it shows, but not what it builds.
    private static readonly HashSet<string> HarmlessOptions = new(
        [
            "nologo", "verbosity", "v", "maxCpuCount", "m", "nodeReuse", "nr", "lowPriority", "low",
            "binaryLogger", "bl", "terminalLogger", "tl", "terminalLoggerParameters", "tlp",
            "consoleLoggerParameters", "clp", "fileLogger", "fl", "fileLoggerParameters", "flp",
            "detailedSummary", "ds", "graphBuild", "graph", "restore", "r"
        ],
        StringComparer.OrdinalIgnoreCase);

    /// <summary>
    ///     Gives the MSBuild.rsp of one folder when it passes options. MSBuild reads the one beside
    ///     itself and the one beside the project or solution it builds, but none from parent folders.
    /// </summary>
    internal static string? FindFolderResponseFile(string directory)
    {
        var path = Path.Combine(directory, FolderResponseFileName);
        return File.Exists(path) && PassesOptions(path) ? path : null;
    }

    /// <summary>Gives the nearest Directory.Build.rsp, from a folder upwards, when it passes options.</summary>
    internal static string? FindInheritedResponseFile(string directory) =>
        FindUpwards(directory, InheritedResponseFileName) is { } path && PassesOptions(path) ? path : null;

    private static bool PassesOptions(string path) => File.ReadLines(path)
        .Select(line => line.Trim())
        .Where(line => !line.StartsWith('#'))
        .SelectMany(line => line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
        .Any(option => !IsHarmlessOption(option));

    // MSBuild accepts "-", "--" and "/". Any other text, such as a quoted one, is not known to be harmless.
    private static bool IsHarmlessOption(string option)
    {
        var name = option.TrimStart('-', '/').Split(':')[0];
        return option[0] is '-' or '/' && HarmlessOptions.Contains(name) && !option.Contains('"');
    }

    /// <summary>
    ///     True when a real build gives a referenced project other properties or targets than a load does,
    ///     or keeps from it one that a solution build passes.
    /// </summary>
    internal static bool BuildsReferencesDifferently(Project evaluated) => evaluated.GetItems("ProjectReference")
        .Any(item => ReferenceProperties.Any(name => item.GetMetadataValue(name).Length > 0)
                     || RemovedReferenceProperties.Any(name => item.GetMetadataValue(name).Split(';').Any(IsPassedToProjects))
                     || !IsOnlyTargetFramework(item.GetMetadataValue("SetTargetFramework")));

    /// <summary>True when a reference keeps properties away from the referenced project.</summary>
    internal static bool RemovesReferenceProperties(Project evaluated) => evaluated.GetItems("ProjectReference")
        .Any(item => RemovedReferenceProperties.Any(name => item.GetMetadataValue(name).Length > 0));

    // The project that is referenced declares that framework, so a load has it as well.
    private static bool IsOnlyTargetFramework(string value) =>
        value.Length == 0
        || (value.StartsWith("TargetFramework=", StringComparison.OrdinalIgnoreCase) && !value.Contains(';'));

    /// <summary>
    ///     Lists the build files that MSBuild adds to the build of the solution itself, when they can
    ///     run something or change what a project gets. No load reads them.
    /// </summary>
    internal static IEnumerable<string> FindSolutionBuildFiles(string solutionPath)
    {
        var folder = Path.GetDirectoryName(solutionPath)!;
        var name = Path.GetFileName(solutionPath);
        return SharedSolutionFiles.Select(file => FindUpwards(folder, file))
            .Append(Path.Combine(folder, $"before.{name}.targets"))
            .Append(Path.Combine(folder, $"after.{name}.targets"))
            .OfType<string>()
            .Where(path => File.Exists(path) && ChangesSolutionBuild(path));
    }

    /// <summary>Lists every path where a file could change the build of the solution, whether it exists or not.</summary>
    internal static IEnumerable<string> ListSolutionBuildCandidates(string solutionPath)
    {
        var folder = Path.GetDirectoryName(solutionPath)!;
        var name = Path.GetFileName(solutionPath);
        return SharedSolutionFiles.SelectMany(file => ListUpwards(folder, file))
            .Append(Path.Combine(folder, $"before.{name}.targets"))
            .Append(Path.Combine(folder, $"after.{name}.targets"))
            .Concat(ListResponseFileCandidates(folder));
    }

    /// <summary>Lists every path where MSBuild looks for options for a folder, whether the file exists or not.</summary>
    internal static IEnumerable<string> ListResponseFileCandidates(string directory) =>
        ListUpwards(directory, InheritedResponseFileName).Append(Path.Combine(directory, FolderResponseFileName));

    private static bool ChangesSolutionBuild(string path)
    {
        try
        {
            using var reader = XmlReader.Create(path, new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null
            });
            return !XDocument.Load(reader).Root!.Elements().All(IsHarmless);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or XmlException)
        {
            return true;
        }
    }

    private static bool IsPassedToProjects(string property) =>
        PassedToProjects.Contains(property.Trim()) || property.Contains("Solution", StringComparison.OrdinalIgnoreCase);

    private static bool IsHarmless(XElement element) =>
        BuildFileInertness.HasName(element, "PropertyGroup")
            ? element.Elements().All(property => !IsPassedToProjects(property.Name.LocalName))
            : BuildFileInertness.HasName(element, "Target") && element.Elements().All(BuildFileInertness.IsMessage);

    private static string? FindUpwards(string directory, string name) =>
        ListUpwards(directory, name).FirstOrDefault(File.Exists);

    private static IEnumerable<string> ListUpwards(string directory, string name)
    {
        for (var folder = new DirectoryInfo(directory); folder is not null; folder = folder.Parent)
            yield return Path.Combine(folder.FullName, name);
    }
}
