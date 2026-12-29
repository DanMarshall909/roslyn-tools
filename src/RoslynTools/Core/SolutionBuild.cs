using System.Xml;

using Microsoft.Build.Construction;
using Microsoft.Build.Exceptions;

namespace RoslynTools.Core;

/// <summary>Knows how a real build of a solution evaluates each of its projects.</summary>
internal sealed class SolutionBuild
{
    /// <summary>The configuration and platform that a load uses when nothing else is asked for.</summary>
    internal const string DefaultConfiguration = "Debug";
    internal const string DefaultPlatform = "AnyCPU";

    private static readonly StringComparer PathComparer = OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase
        : StringComparer.Ordinal;

    private readonly Dictionary<string, ProjectConfigurationInSolution> _projects = new(PathComparer);

    private SolutionBuild(string solutionPath) => SolutionPath = solutionPath;

    internal string SolutionPath { get; }

    /// <summary>False when MSBuild cannot read the solution, so that nothing else here is known.</summary>
    internal bool IsReadable { get; private init; }

    /// <summary>True when a real build gives a project another configuration or platform than a load does.</summary>
    internal bool ChangesConfiguration { get; private set; }

    internal static SolutionBuild Read(string solutionPath, string configuration)
    {
        var fullPath = Path.GetFullPath(solutionPath);
        try
        {
            var solution = SolutionFile.Parse(fullPath);
            var build = new SolutionBuild(fullPath) { IsReadable = true };
            build.ReadConfigurations(solution, configuration);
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

    private void ReadConfigurations(SolutionFile solution, string configuration)
    {
        // A real build uses the first configuration when the solution does not declare this one.
        var isDeclared = solution.SolutionConfigurations.Any(declared => Same(declared.ConfigurationName, configuration));
        var built = isDeclared ? configuration : solution.GetDefaultConfigurationName();
        ChangesConfiguration = !Same(built, configuration);
        var platform = solution.GetDefaultPlatformName();
        foreach (var project in solution.ProjectsInOrder)
        {
            var mapping = project.ProjectConfigurations
                .FirstOrDefault(candidate => Same(candidate.Key, $"{built}|{platform}")).Value;
            if (mapping is null)
                continue;

            _projects[Path.GetFullPath(project.AbsolutePath)] = mapping;
            ChangesConfiguration |= !Same(mapping.ConfigurationName, configuration)
                                    || !Same(mapping.PlatformName, DefaultPlatform);
        }
    }

    private static bool Same(string left, string right) => left.Equals(right, StringComparison.OrdinalIgnoreCase);
}
