using System.Diagnostics;
using RoslynTools.Core;
using RoslynTools.Daemon.Rpc;

namespace RoslynTools.Daemon;

internal enum DaemonStartOutcome
{
    AlreadyRunning,
    Ready,
    Failed
}

internal enum DaemonStopOutcome
{
    NotRunning,

    /// <summary>No daemon was found, but another rt process is using the engine.</summary>
    EngineInUse,
    Stopped,
    Killed,
    Unresponsive
}

/// <summary>How long the control commands wait before they speak, or stop being patient.</summary>
/// <param name="Notice">Silence allowed before the user is told what the command waits for.</param>
/// <param name="Answer">Time for a listening daemon to act on a stop request.</param>
/// <param name="Finish">Time for a daemon that no longer listens to finish and exit.</param>
internal sealed record DaemonControlTiming(TimeSpan Notice, TimeSpan Answer, TimeSpan Finish)
{
    internal static DaemonControlTiming Default { get; } = new(
        TimeSpan.FromSeconds(2),
        TimeSpan.FromSeconds(5),
        TimeSpan.FromSeconds(60));
}

/// <summary>
///     Starts and stops the shared daemon for the control commands, through the same launcher
///     that every other rt host uses.
/// </summary>
internal sealed class DaemonClient
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(100);
    private readonly IDaemonLauncher _launcher;
    private readonly IDaemonProbe _probe;
    private readonly DaemonControlTiming _timing;

    public DaemonClient(IDaemonLauncher launcher, IDaemonProbe probe)
        : this(launcher, probe, DaemonControlTiming.Default)
    {
    }

    internal DaemonClient(IDaemonLauncher launcher, IDaemonProbe probe, DaemonControlTiming timing)
    {
        _launcher = launcher;
        _probe = probe;
        _timing = timing;
    }

    internal async Task<DaemonStartOutcome> StartAsync(CancellationToken cancellationToken = default)
    {
        if (await _probe.IsReachableAsync(cancellationToken))
        {
            return DaemonStartOutcome.AlreadyRunning;
        }

        // The daemon does not run in this directory, so name it: its global.json selects the SDK.
        var starting = _launcher.EnsureStartedAsync(Directory.GetCurrentDirectory(), cancellationToken);
        if (await Task.WhenAny(starting, Task.Delay(_timing.Notice, cancellationToken)) != starting)
        {
            RtLog.Info("Waiting for the daemon to be ready. A running rt command must finish first.");
        }

        return await starting ? DaemonStartOutcome.Ready : DaemonStartOutcome.Failed;
    }

    /// <summary>
    ///     Returns once the daemon has really gone. An accepted stop waits as long as the current
    ///     work needs; only a daemon that does not answer is killed.
    /// </summary>
    internal async Task<DaemonStopOutcome> StopAsync(CancellationToken cancellationToken = default)
    {
        var daemon = _probe.FindDaemon();
        var isListening = await _probe.IsReachableAsync(cancellationToken);
        if (!isListening && daemon is null)
        {
            if (_probe.IsEngineHeld())
            {
                return DaemonStopOutcome.EngineInUse;
            }

            _probe.ForgetStoppedDaemon();
            return DaemonStopOutcome.NotRunning;
        }

        var stopped = isListening
            ? await RequestStopAndWaitAsync(daemon, cancellationToken)
            // It may be finishing its last request after an earlier stop, so do not kill it at once.
            : await WaitUntilGoneAsync(daemon, _timing.Finish, cancellationToken);
        if (stopped)
        {
            _probe.ForgetStoppedDaemon();
            return DaemonStopOutcome.Stopped;
        }

        if (daemon is null || !await _probe.KillAsync(daemon, cancellationToken))
        {
            return DaemonStopOutcome.Unresponsive;
        }

        _probe.ForgetStoppedDaemon();
        return DaemonStopOutcome.Killed;
    }

    private async Task<bool> RequestStopAndWaitAsync(
        DaemonStateFile? daemon,
        CancellationToken cancellationToken)
    {
        await _launcher.RequestStopAsync(instanceId: null, cancellationToken);

        // A daemon that accepts the request closes its pipe at once, before it finishes its work.
        var waited = Stopwatch.StartNew();
        while (!HasGone(daemon) && await _probe.IsReachableAsync(cancellationToken))
        {
            if (waited.Elapsed >= _timing.Answer)
            {
                return false;
            }

            await Task.Delay(PollInterval, cancellationToken);
        }

        return await WaitUntilGoneAsync(daemon, limit: null, cancellationToken);
    }

    private async Task<bool> WaitUntilGoneAsync(
        DaemonStateFile? daemon,
        TimeSpan? limit,
        CancellationToken cancellationToken)
    {
        var waited = Stopwatch.StartNew();
        var noticed = false;
        while (!HasGone(daemon))
        {
            if (waited.Elapsed >= limit)
            {
                return false;
            }

            if (!noticed && waited.Elapsed >= _timing.Notice)
            {
                noticed = true;
                RtLog.Info("The daemon is finishing its current work. Waiting for it to stop.");
            }

            await Task.Delay(PollInterval, cancellationToken);
        }

        return true;
    }

    // Either is enough. After a daemon exits, another rt process may take the lock. A process whose
    // parent never collects it, as in some containers, looks alive for ever but holds no lock.
    private bool HasGone(DaemonStateFile? daemon) =>
        !_probe.IsEngineHeld() || (daemon is not null && !_probe.IsRunning(daemon));
}
