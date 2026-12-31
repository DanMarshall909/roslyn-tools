using System.Globalization;

namespace RoslynTools.Core;

/// <summary>
///     Gives the MSBuild properties that a workspace load uses, so that it can be compared with a real build.
/// </summary>
internal static class LoadProperties
{
    // MSBuild property name used to redirect obj/ output; suffixed with a directory separator
    // so MSBuild treats it as a folder (otherwise `obj.123/file.dll` style paths result).
    private const string BaseIntermediateOutputPathProperty = "BaseIntermediateOutputPath";

    // Env var that opts in to per-process obj isolation. See ResolveIsolatedObjPath.
    private const string IsolatedObjEnvVar = "RT_ISOLATED_OBJ";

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

    /// <summary>Gives the properties that a load sets for every project of a solution.</summary>
    internal static async Task<Dictionary<string, string>> ReadForWorkspaceAsync(
        string solutionPath, CancellationToken cancellationToken)
    {
        var configuration = Environment.GetEnvironmentVariable("Configuration") ?? SolutionBuild.DefaultConfiguration;
        var solutionBuild = await SolutionBuild.ReadAsync(
            solutionPath, configuration, Environment.GetEnvironmentVariable("Platform"), cancellationToken);
        var properties = new Dictionary<string, string>
        {
            // Essential for legacy web projects that import TypeScript/EF Design targets
            // which may not be present in all environments.
            { "SkipUnrecognizedProjects", "true" },
            // A solution build passes both. Without them a shared build file that tests the configuration
            // before the SDK sets its default would be read differently.
            { "Configuration", configuration },
            { "Platform", solutionBuild.Platform }
        };

        // AC4 of US-075: when RT_ISOLATED_OBJ=1, redirect obj/ output to a per-process
        // temp directory so parallel `rt analyze ...` agents don't race on shared
        // obj/Debug file locks. Opt-in to preserve cold-start obj cache for humans.
        var isolatedObj = ResolveIsolatedObjPath();
        if (isolatedObj is not null)
            properties[BaseIntermediateOutputPathProperty] = isolatedObj;
        return properties;
    }

    /// <summary>
    ///     Returns the per-process <c>BaseIntermediateOutputPath</c> when
    ///     <c>RT_ISOLATED_OBJ=1</c> is set in the environment, otherwise
    ///     <see langword="null" /> (shared obj/ — default).
    ///
    ///     Set this env var on parallel-agent shells so simultaneous
    ///     <c>rt analyze …</c> invocations don't race on shared <c>obj/Debug</c>
    ///     file locks. Trade-off: every process gets a cold obj cache.
    /// </summary>
    internal static string? ResolveIsolatedObjPath()
    {
        var flag = Environment.GetEnvironmentVariable(IsolatedObjEnvVar);
        if (string.IsNullOrWhiteSpace(flag) || flag is "0" or "false" or "False")
            return null;

        var pid = Environment.ProcessId.ToString(CultureInfo.InvariantCulture);
        var path = Path.Combine(Path.GetTempPath(), "rt-obj", pid);
        // Trailing separator: MSBuild requires it on directory-shaped properties.
        return path.EndsWith(Path.DirectorySeparatorChar) ? path : path + Path.DirectorySeparatorChar;
    }
}
