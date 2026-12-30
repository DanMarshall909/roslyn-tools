namespace RoslynTools.Core;

/// <summary>
///     Gives the MSBuild properties that a workspace load uses, so that it can be compared with a real build.
/// </summary>
internal static class LoadProperties
{
    /// <summary>
    ///     What Roslyn's build host sets for every project. The test
    ///     <c>a_load_uses_the_properties_that_are_compared</c> fails when Roslyn changes one of these.
    /// </summary>
    internal static IReadOnlyDictionary<string, string> SetByRoslyn { get; } =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["DesignTimeBuild"] = "true",
            // Roslyn passes this with a backslash on every operating system.
            ["NonExistentFile"] = @"__NonExistentSubDir__\__NonExistentFile__",
            ["BuildProjectReferences"] = "false",
            ["BuildingProject"] = "false",
            ["ProvideCommandLineArgs"] = "true",
            ["SkipCompilerExecution"] = "true",
            ["ContinueOnError"] = "ErrorAndContinue",
            ["ShouldUnsetParentConfigurationAndPlatform"] = "false"
        };

    internal static Dictionary<string, string> Create(
        IReadOnlyDictionary<string, string> workspaceProperties, string? solutionPath)
    {
        var properties = new Dictionary<string, string>(SetByRoslyn, StringComparer.OrdinalIgnoreCase);
        foreach (var (name, value) in workspaceProperties)
            properties[name] = value;
        if (solutionPath is not null)
            properties["SolutionDir"] = SolutionBuild.FolderOf(solutionPath);
        return properties;
    }
}
