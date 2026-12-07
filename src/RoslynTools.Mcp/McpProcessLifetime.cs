using System.Runtime;
using RoslynTools.Core;

namespace RoslynTools.Mcp;

/// <summary>
///     Keeps an MCP stdio host cheap while it waits and gone once its client is: it releases
///     idle cached workspaces, stops the host when the launching process exits, and bounds how
///     long shutdown may take.
/// </summary>
internal sealed class McpProcessLifetime : IAsyncDisposable
{
    private static readonly TimeSpan MinimumSweepInterval = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan MaximumSweepInterval = TimeSpan.FromMinutes(1);

    private readonly CancellationTokenSource _stopping = new();
    private readonly Task _parentWatch;
    private readonly Task _idleSweep;

    private McpProcessLifetime(
        McpProcessLifetimeOptions options,
        ReadOnlyWorkspaceSessionCache? workspaceCache,
        CancellationTokenSource shutdown)
    {
        _parentWatch = WatchParentAsync(options.ParentProcessIdOverride, shutdown, _stopping.Token);
        _idleSweep = options.IdleWorkspaceRelease is { } idle && workspaceCache is not null
            ? SweepIdleWorkspacesAsync(workspaceCache, idle, _stopping.Token)
            : Task.CompletedTask;
    }

    /// <summary>
    ///     Starts watching. Cancels <paramref name="shutdown" /> when the launching process exits.
    /// </summary>
    internal static McpProcessLifetime Start(
        McpProcessLifetimeOptions options,
        ReadOnlyWorkspaceSessionCache? workspaceCache,
        CancellationTokenSource shutdown) => new(options, workspaceCache, shutdown);

    /// <summary>
    ///     Ends the process after <paramref name="grace" /> if orderly shutdown has not finished,
    ///     so disposal blocked behind an in-flight workspace load cannot leave an orphan host.
    /// </summary>
    internal static void ExitIfShutdownStalls(TimeSpan grace)
    {
        var watchdog = new Thread(() =>
        {
            Thread.Sleep(grace);
            RtLog.Warning("Shutdown did not finish within {Grace}; exiting.", grace);
            Environment.Exit(0);
        })
        {
            IsBackground = true,
            Name = "rt-mcp-shutdown-watchdog"
        };
        watchdog.Start();
    }

    public async ValueTask DisposeAsync()
    {
        await _stopping.CancelAsync();
        try
        {
            await Task.WhenAll(_parentWatch, _idleSweep);
        }
        catch (OperationCanceledException)
        {
        }

        _stopping.Dispose();
    }

    private static async Task WatchParentAsync(
        int? overrideProcessId,
        CancellationTokenSource shutdown,
        CancellationToken stopping)
    {
        var exited = await ParentProcess.WaitForExitAsync(overrideProcessId, stopping);
        RtLog.Info("Parent process {ProcessId} exited; stopping the MCP server.", exited);
        await shutdown.CancelAsync();
    }

    private static async Task SweepIdleWorkspacesAsync(
        ReadOnlyWorkspaceSessionCache workspaceCache,
        TimeSpan idle,
        CancellationToken stopping)
    {
        var interval = TimeSpan.FromTicks(Math.Clamp(
            idle.Ticks / 4,
            MinimumSweepInterval.Ticks,
            MaximumSweepInterval.Ticks));
        using var timer = new PeriodicTimer(interval);
        while (await timer.WaitForNextTickAsync(stopping))
        {
            var released = workspaceCache.ReleaseIdle(idle);
            if (released == 0)
                continue;

            RtLog.Info("Released {Count} workspace(s) idle for {Idle}.", released, idle);
            // Return the freed workspace memory to the OS rather than holding it in the heap.
            GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
        }
    }
}
