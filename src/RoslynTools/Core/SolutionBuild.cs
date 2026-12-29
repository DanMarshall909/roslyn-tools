using System.Xml;

using Microsoft.Build.Construction;
using Microsoft.Build.Exceptions;

namespace RoslynTools.Core;

/// <summary>Knows how a real build of a solution evaluates each of its projects.</summary>
internal sealed class SolutionBuild
{
    /// <summary>The configuration and platform that a load uses when neither the environment nor the solution selects another.</summary>
    internal const string DefaultConfiguration = "Debug";
    internal const string DefaultPlatform = "AnyCPU";

    private const string CSharpProjectExtension = ".csproj";

    private static readonly StringComparer PathComparer = OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase
        : StringComparer.Ordinal;

    private readonly Dictionary<string, ProjectConfigurationInSolution> _projects = new(PathComparer);

    private SolutionBuild(string solutionPath) => SolutionPath = solutionPath;

    internal string SolutionPath { get; }

    /// <summary>False when MSBuild cannot read the solution, so that nothing else here is known.</summary>
    internal bool IsReadable { get; private init; }

    /// <summary>The platform that a load must use to see what a real build of the solution compiles.</summary>
    internal string Platform { get; private set; } = DefaultPlatform;

    /// <summary>True when a real build gives a project another configuration or platform than a load does.</summary>
    internal bool ChangesConfiguration { get; private set; }

    /// <summary>Reads what a real build gives each project of a solution.</summary>
    /// <param name="solutionPath">The solution to read.</param>
    /// <param name="configuration">The configuration a load uses.</param>
    /// <param name="requestedPlatform">The solution platform that the environment selects, if any.</param>
    internal static SolutionBuild Read(string solutionPath, string configuration, string? requestedPlatform)
    {
        var fullPath = Path.GetFullPath(solutionPath);
        try
        {
            var solution = SolutionFile.Parse(fullPath);
            var build = new SolutionBuild(fullPath) { IsReadable = true };
            build.ReadConfigurations(solution, configuration, requestedPlatform);
            return build;
        }
        catch (Exception exception) when (exception is InvalidProjectFileException
                                               or IOException
                                               or UnauthorizedAccessException
                                               or XmlException)
        {
            return new SolutionBuild(fullPath);
        }
    }

    internal static string FolderOf(string solutionPath) =>
        Path.GetDirectoryName(Path.GetFullPath(solutionPath))!.TrimEnd(Path.DirectorySeparatorChar)
        + Path.DirectorySeparatorChar;

    /// <summary>
    ///     Gives the properties a real build of the solution uses for one project. MSBuild leaves the
    ///     configuration out for a project that is only referenced, and not listed in the solution.
    /// </summary>
    internal Dictionary<string, string> PropertiesFor(
        string projectPath, IReadOnlyDictionary<string, string> workspaceProperties)
    {
        var properties = new Dictionary<string, string>(workspaceProperties, StringComparer.OrdinalIgnoreCase);
        if (!IsReadable)
            return properties;

        properties.Remove("Configuration");
        properties.Remove("Platform");
        if (_projects.TryGetValue(Path.GetFullPath(projectPath), out var project))
        {
            properties["Configuration"] = project.ConfigurationName;
            properties["Platform"] = project.PlatformName;
        }

        properties["SolutionDir"] = FolderOf(SolutionPath);
        properties["SolutionExt"] = Path.GetExtension(SolutionPath);
        properties["SolutionFileName"] = Path.GetFileName(SolutionPath);
        properties["SolutionName"] = Path.GetFileNameWithoutExtension(SolutionPath);
        properties["SolutionPath"] = SolutionPath;
        properties["BuildingSolutionFile"] = "true";
        properties["CurrentSolutionConfigurationContents"] = "<SolutionConfiguration />";
        return properties;
    }

    private void ReadConfigurations(SolutionFile solution, string configuration, string? requestedPlatform)
    {
        // A real build uses the first configuration when the solution does not declare this one.
        var isDeclared = solution.SolutionConfigurations.Any(declared => Same(declared.ConfigurationName, configuration));
        var built = isDeclared ? configuration : solution.GetDefaultConfigurationName();
        ChangesConfiguration = !Same(built, configuration);
        var platform = solution.SolutionConfigurations
                           .Select(declared => declared.PlatformName)
                           .FirstOrDefault(declared => Same(declared, requestedPlatform ?? ""))
                       ?? solution.GetDefaultPlatformName();
        foreach (var project in solution.ProjectsInOrder)
        {
            var mapping = project.ProjectConfigurations
                .FirstOrDefault(candidate => Same(candidate.Key, $"{built}|{platform}")).Value;
            if (mapping is null)
                continue;

            _projects[Path.GetFullPath(project.AbsolutePath)] = mapping;
        }

        // A load gives every project the same platform, so it can follow the solution only when that does too.
        var platforms = _projects
            .Where(project => Same(Path.GetExtension(project.Key), CSharpProjectExtension))
            .Select(project => project.Value.PlatformName)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (platforms.Length == 1)
            Platform = platforms[0];
        ChangesConfiguration |= _projects.Values.Any(mapping =>
            !Same(mapping.ConfigurationName, configuration) || !Same(mapping.PlatformName, Platform));
    }

    private static bool Same(string left, string right) => left.Equals(right, StringComparison.OrdinalIgnoreCase);
}
