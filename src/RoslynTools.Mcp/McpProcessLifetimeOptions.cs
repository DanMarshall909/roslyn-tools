using System.Globalization;

namespace RoslynTools.Mcp;

/// <summary>
///     Startup settings that bound how long an MCP stdio host keeps resources and itself alive.
/// </summary>
/// <param name="IdleWorkspaceRelease">
///     How long a cached read-only workspace may go unused before the host releases it, or
///     <see langword="null" /> to keep workspaces until eviction or exit.
/// </param>
/// <param name="ParentProcessIdOverride">
///     The process whose exit stops the host, for launchers that sit between the MCP client and
///     the host. <see langword="null" /> watches the host's own parent.
/// </param>
internal sealed record McpProcessLifetimeOptions(
    TimeSpan? IdleWorkspaceRelease,
    int? ParentProcessIdOverride)
{
    internal const string IdleReleaseEnvironmentVariable = "RT_MCP_IDLE_RELEASE_SECONDS";
    internal const string ParentProcessEnvironmentVariable = "RT_MCP_PARENT_PID";
    internal static readonly TimeSpan DefaultIdleWorkspaceRelease = TimeSpan.FromMinutes(10);

    /// <summary>
    ///     Reads the settings from the environment. An invalid value keeps that setting's default
    ///     and adds a warning naming the variable.
    /// </summary>
    internal static McpProcessLifetimeOptions FromEnvironment(
        Func<string, string?> getEnvironmentVariable,
        out IReadOnlyList<string> warnings)
    {
        var problems = new List<string>();
        TimeSpan? idleRelease = DefaultIdleWorkspaceRelease;
        int? parentProcessId = null;

        var idleValue = getEnvironmentVariable(IdleReleaseEnvironmentVariable);
        if (!string.IsNullOrWhiteSpace(idleValue))
        {
            if (double.TryParse(idleValue, NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds)
                && seconds >= 0
                && double.IsFinite(seconds))
                idleRelease = seconds == 0 ? null : TimeSpan.FromSeconds(seconds);
            else
                problems.Add(
                    $"{IdleReleaseEnvironmentVariable}='{idleValue}' is not a non-negative number of seconds; "
                    + $"using {DefaultIdleWorkspaceRelease.TotalSeconds.ToString(CultureInfo.InvariantCulture)}.");
        }

        var parentValue = getEnvironmentVariable(ParentProcessEnvironmentVariable);
        if (!string.IsNullOrWhiteSpace(parentValue))
        {
            if (int.TryParse(parentValue, NumberStyles.None, CultureInfo.InvariantCulture, out var processId)
                && processId > 0)
                parentProcessId = processId;
            else
                problems.Add(
                    $"{ParentProcessEnvironmentVariable}='{parentValue}' is not a process ID; "
                    + "watching the host's own parent instead.");
        }

        warnings = problems;
        return new McpProcessLifetimeOptions(idleRelease, parentProcessId);
    }
}
