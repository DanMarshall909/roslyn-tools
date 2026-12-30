using System.Xml;

using Microsoft.Build.Exceptions;
using Microsoft.VisualStudio.SolutionPersistence.Model;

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

    private readonly Dictionary<string, SolutionProjectBuild> _projects = new(PathComparer);

    private SolutionBuild(string solutionPath) => SolutionPath = solutionPath;

    internal string SolutionPath { get; }

    /// <summary>False when the solution cannot be read, so that nothing else here is known.</summary>
    internal bool IsReadable { get; private init; }

    /// <summary>The platform that a load must use to see what a real build of the solution compiles.</summary>
    internal string Platform { get; private set; } = DefaultPlatform;

    /// <summary>True when a real build gives a project another configuration or platform than a load does.</summary>
    internal bool ChangesConfiguration { get; private set; }

    /// <summary>Reads what a real build gives each project of a solution.</summary>
    /// <param name="solutionPath">The solution to read.</param>
    /// <param name="configuration">The configuration a load uses.</param>
    /// <param name="requestedPlatform">The solution platform that the environment selects, if any.</param>
    /// <param name="cancellationToken">Stops the reading.</param>
    internal static async Task<SolutionBuild> ReadAsync(
        string solutionPath, string configuration, string? requestedPlatform, CancellationToken cancellationToken)
    {
        var fullPath = Path.GetFullPath(solutionPath);
        try
        {
            var solution = await SolutionContent.ReadAsync(fullPath, cancellationToken);
            var build = new SolutionBuild(fullPath) { IsReadable = true };
            build.ReadConfigurations(solution, configuration, requestedPlatform);
            return build;
        }
        catch (Exception exception) when (exception is InvalidProjectFileException
                                               // The XML reader throws this one, and a SolutionException is one too.
                                               or FormatException
                                               or SolutionArgumentException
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
            properties["Configuration"] = project.Configuration;
            properties["Platform"] = project.Platform;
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

    private void ReadConfigurations(SolutionContent solution, string configuration, string? requestedPlatform)
    {
        // A real build uses the first configuration when the solution does not declare this one.
        // It passes the name as the solution spells it, and a project can compare names with their case.
        var built = solution.Configurations.FirstOrDefault(declared => Same(declared, configuration))
                    ?? solution.DefaultConfiguration;
        ChangesConfiguration = !Same(built, configuration);
        var platform = solution.Platforms.FirstOrDefault(declared => Same(declared, requestedPlatform ?? ""))
                       ?? solution.DefaultPlatform;
        foreach (var project in solution.ProjectsFor(built, platform))
            _projects[project.ProjectPath] = project;

        // A load gives every project the same platform, so it can follow the solution only when that does too.
        var platforms = _projects
            .Where(project => Same(Path.GetExtension(project.Key), CSharpProjectExtension))
            .Select(project => project.Value.Platform)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (platforms.Length == 1)
            Platform = platforms[0];
        ChangesConfiguration |= _projects.Values.Any(project =>
            !Same(project.Configuration, configuration) || !Same(project.Platform, Platform));
    }

    private static bool Same(string left, string right) => left.Equals(right, StringComparison.OrdinalIgnoreCase);
}
