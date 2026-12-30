using Microsoft.Build.Construction;
using Microsoft.VisualStudio.SolutionPersistence.Model;
using Microsoft.VisualStudio.SolutionPersistence.Serializer;

namespace RoslynTools.Core;

/// <summary>What a solution file says about the configurations it has and gives to its projects.</summary>
internal sealed class SolutionContent
{
    private const string XmlExtension = ".slnx";
    private const string AnyCpu = "Any CPU";

    // MSBuild prefers these names, in this order, when nobody asks for a configuration or platform.
    private static readonly string[] PreferredConfigurations = ["Debug"];
    private static readonly string[] PreferredPlatforms = ["Mixed Platforms", AnyCpu];

    internal required IReadOnlyList<string> Configurations { get; init; }

    internal required IReadOnlyList<string> Platforms { get; init; }

    internal required string DefaultConfiguration { get; init; }

    internal required string DefaultPlatform { get; init; }

    /// <summary>Gives the configuration of every project that has one for a solution configuration and platform.</summary>
    internal required Func<string, string, IEnumerable<SolutionProjectBuild>> ProjectsFor { get; init; }

    /// <summary>Reads a solution file, or throws when it is not valid.</summary>
    internal static async Task<SolutionContent> ReadAsync(string solutionPath, CancellationToken cancellationToken) =>
        Path.GetExtension(solutionPath).Equals(XmlExtension, StringComparison.OrdinalIgnoreCase)
            // The MSBuild of an SDK before .NET 9.0.200 cannot read this format, but Roslyn's reader always can.
            ? FromModel(solutionPath, await SolutionSerializers.SlnXml.OpenAsync(solutionPath, cancellationToken))
            : FromMSBuild(SolutionFile.Parse(solutionPath));

    private static SolutionContent FromMSBuild(SolutionFile solution) => new()
    {
        Configurations = solution.SolutionConfigurations.Select(declared => declared.ConfigurationName).ToArray(),
        Platforms = solution.SolutionConfigurations.Select(declared => declared.PlatformName).ToArray(),
        DefaultConfiguration = solution.GetDefaultConfigurationName(),
        DefaultPlatform = solution.GetDefaultPlatformName(),
        ProjectsFor = (configuration, platform) =>
            from project in solution.ProjectsInOrder
            let build = project.ProjectConfigurations
                .FirstOrDefault(candidate => Same(candidate.Key, $"{configuration}|{platform}")).Value
            where build is not null
            select new SolutionProjectBuild(
                Path.GetFullPath(project.AbsolutePath), build.ConfigurationName, build.PlatformName)
    };

    private static SolutionContent FromModel(string solutionPath, SolutionModel solution)
    {
        var folder = Path.GetDirectoryName(solutionPath)!;
        return new SolutionContent
        {
            Configurations = solution.BuildTypes,
            Platforms = solution.Platforms,
            DefaultConfiguration = Prefer(PreferredConfigurations, solution.BuildTypes),
            DefaultPlatform = Prefer(PreferredPlatforms, solution.Platforms),
            ProjectsFor = (configuration, platform) =>
                from project in solution.SolutionProjects
                let build = project.GetProjectConfiguration(configuration, platform)
                where build.BuildType is not null && build.Platform is not null
                select new SolutionProjectBuild(
                    Path.GetFullPath(project.FilePath, folder), build.BuildType!, ProjectPlatform(build.Platform!))
        };
    }

    // Projects write this name without the space.
    private static string ProjectPlatform(string platform) =>
        Same(platform, AnyCpu) ? SolutionBuild.DefaultPlatform : platform;

    private static string Prefer(string[] preferred, IReadOnlyList<string> declared) =>
        preferred.FirstOrDefault(name => declared.Contains(name, StringComparer.OrdinalIgnoreCase))
        ?? (declared.Count > 0 ? declared[0] : "");

    private static bool Same(string left, string right) => left.Equals(right, StringComparison.OrdinalIgnoreCase);
}

/// <summary>The configuration and platform that a solution builds one project with.</summary>
internal sealed record SolutionProjectBuild(string ProjectPath, string Configuration, string Platform);
