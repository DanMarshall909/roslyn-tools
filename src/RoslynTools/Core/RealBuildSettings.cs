using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

using Microsoft.Build.Evaluation;

namespace RoslynTools.Core;

/// <summary>
///     Finds settings that a real build applies from outside the project and that a load does not:
///     response files, the solution's configuration mapping and how references are built.
/// </summary>
internal static partial class RealBuildSettings
{
    private const string InheritedResponseFileName = "Directory.Build.rsp";
    private const string FolderResponseFileName = "MSBuild.rsp";
    private const string AnyPlatform = "AnyCPU";

    // Targets names what a real build runs in the reference. A load asks only for the output path.
    private static readonly string[] ReferenceProperties =
    [
        "Targets",
        "AdditionalProperties", "Properties", "UndefineProperties", "GlobalPropertiesToRemove",
        "SetConfiguration", "SetPlatform", "SetTargetFramework"
    ];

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
    internal static string? FindInheritedResponseFile(string directory)
    {
        for (var folder = new DirectoryInfo(directory); folder is not null; folder = folder.Parent)
        {
            var path = Path.Combine(folder.FullName, InheritedResponseFileName);
            if (File.Exists(path))
                return PassesOptions(path) ? path : null;
        }

        return null;
    }

    private static bool PassesOptions(string path) =>
        File.ReadLines(path).Any(line => line.Trim() is { Length: > 0 } text && text[0] != '#');

    internal static bool BuildsReferencesDifferently(Project evaluated) => evaluated.GetItems("ProjectReference")
        .Any(item => ReferenceProperties.Any(name => item.GetMetadataValue(name).Length > 0));

    /// <summary>True when the solution builds a project with another configuration or platform.</summary>
    internal static bool MapsConfiguration(string solutionPath, string configuration)
    {
        if (Path.GetExtension(solutionPath).Equals(".slnx", StringComparison.OrdinalIgnoreCase))
        {
            using var reader = XmlReader.Create(solutionPath, new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null
            });
            return XmlSolutionMaps(XDocument.Load(reader), configuration);
        }

        return TextSolutionMaps(File.ReadAllText(solutionPath), configuration);
    }

    private static bool TextSolutionMaps(string solution, string configuration)
    {
        if (LacksConfiguration(
                DeclaredRegex().Matches(solution).Select(match => match.Groups["name"].Value).ToArray(),
                configuration))
            return true;

        var mappings = MappingRegex().Matches(solution)
            .Where(match => Same(match.Groups["solution"].Value, configuration))
            .ToArray();
        var defaultPlatform = DefaultPlatform(mappings.Select(match => match.Groups["platform"].Value));
        return mappings.Any(match =>
            (defaultPlatform is null || Same(match.Groups["platform"].Value, defaultPlatform))
            && (!Same(match.Groups["project"].Value, configuration)
                || !IsAnyPlatform(match.Groups["projectPlatform"].Value)));
    }

    private static bool XmlSolutionMaps(XDocument solution, string configuration)
    {
        var configurations = solution.Descendants("Configurations").Elements("BuildType")
            .Select(element => (string?)element.Attribute("Name") ?? "")
            .ToArray();
        if (LacksConfiguration(configurations, configuration))
            return true;

        var platforms = solution.Descendants("Configurations").Elements("Platform")
            .Select(element => (string?)element.Attribute("Name") ?? "")
            .ToArray();
        var defaultPlatform = platforms.Length == 0 ? AnyPlatform : DefaultPlatform(platforms);
        return solution.Descendants("Project").Elements().Any(rule =>
        {
            var target = (string?)rule.Attribute("Project") ?? "";
            return Applies((string?)rule.Attribute("Solution"), configuration, defaultPlatform)
                   && ((rule.Name == "BuildType" && !Same(target, configuration))
                       || (rule.Name == "Platform" && !IsAnyPlatform(target)));
        });
    }

    // A real build uses the first configuration when the solution does not declare this one.
    private static bool LacksConfiguration(string[] declared, string configuration) =>
        declared.Length > 0 && !declared.Any(name => Same(name, configuration));

    // A rule applies to "configuration|platform", where either side can be an asterisk.
    private static bool Applies(string? filter, string configuration, string? defaultPlatform)
    {
        var parts = (filter ?? "*|*").Split('|');
        return (parts[0] == "*" || Same(parts[0], configuration))
               && (parts.Length == 1
                   || parts[1] == "*"
                   || defaultPlatform is null
                   || Same(parts[1], defaultPlatform)
                   || (IsAnyPlatform(parts[1]) && IsAnyPlatform(defaultPlatform)));
    }

    // MSBuild prefers these two. Null means the first platform, so every mapping is considered.
    private static string? DefaultPlatform(IEnumerable<string> platforms)
    {
        var names = platforms.ToArray();
        return names.FirstOrDefault(name => Same(name, "Mixed Platforms")) ?? names.FirstOrDefault(IsAnyPlatform);
    }

    private static bool IsAnyPlatform(string platform) => Same(platform.Replace(" ", ""), AnyPlatform);

    private static bool Same(string left, string right) => left.Equals(right, StringComparison.OrdinalIgnoreCase);

    // A line of the SolutionConfigurationPlatforms section, such as "Debug|Any CPU = Debug|Any CPU".
    [GeneratedRegex(@"^\s*(?<name>[^{|=\r\n]+)\|[^=\r\n]+=\s*\k<name>\|", RegexOptions.Multiline)]
    private static partial Regex DeclaredRegex();

    [GeneratedRegex(
        @"^\s*\{[^}]+\}\.(?<solution>[^|\r\n]+)\|(?<platform>[^=\r\n]+)\.ActiveCfg\s*=\s*(?<project>[^|\r\n]+)\|(?<projectPlatform>[^\r\n]+?)\s*$",
        RegexOptions.Multiline)]
    private static partial Regex MappingRegex();
}
