using System.ComponentModel;
using System.Diagnostics;
using RoslynTools.Daemon.Rpc;

namespace RoslynTools.Daemon;

/// <summary>What the control commands can observe about, and do to, the daemon process.</summary>
internal interface IDaemonProbe
{
    Task<bool> IsReachableAsync(CancellationToken cancellationToken);

    /// <summary>True while any rt process, daemon or not, may hold a loaded workspace.</summary>
    bool IsEngineHeld();

    /// <summary>The recorded daemon while its process still runs; otherwise null.</summary>
    DaemonStateFile? FindDaemon();

    /// <summary>
    ///     Whether that process still runs. It removes its record just before it exits, so a
    ///     missing record does not prove that it has gone.
    /// </summary>
    bool IsRunning(DaemonStateFile daemon);

    Task<bool> KillAsync(DaemonStateFile daemon, CancellationToken cancellationToken);

    /// <summary>Removes a state file whose daemon has gone without removing it.</summary>
    void ForgetStoppedDaemon();
}

/// <summary>Observes the daemon on this machine through its pipe, lock and state file.</summary>
internal sealed class LocalDaemonProbe : IDaemonProbe
{
    private const string RtProcessName = "rt";
    private const string DotnetProcessName = "dotnet";
    private static readonly TimeSpan KillTimeout = TimeSpan.FromSeconds(5);

    public Task<bool> IsReachableAsync(CancellationToken cancellationToken) =>
        DaemonLauncher.IsPipeReachableAsync(cancellationToken);

    public bool IsEngineHeld() => ExclusiveFileLease.IsHeld(DaemonStatePaths.EngineLockFile);

    public DaemonStateFile? FindDaemon()
    {
        if (DaemonState.TryRead() is not { } state)
        {
            return null;
        }

        using var process = Open(state);
        return process is null ? null : state;
    }

    public bool IsRunning(DaemonStateFile daemon)
    {
        using var process = Open(daemon);
        return process is not null;
    }

    public async Task<bool> KillAsync(DaemonStateFile daemon, CancellationToken cancellationToken)
    {
        using var process = Open(daemon);
        if (process is null)
        {
            return true;
        }

        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(KillTimeout);
            process.Kill();
            await process.WaitForExitAsync(deadline.Token);
            return true;
        }
        catch (Exception exception) when (exception is InvalidOperationException
                                              or Win32Exception
                                              or NotSupportedException
                                          || exception is OperationCanceledException
                                          && !cancellationToken.IsCancellationRequested)
        {
            return false;
        }
    }

    public void ForgetStoppedDaemon()
    {
        // A daemon started since then has written its own record, which must stay.
        if (FindDaemon() is null)
        {
            DaemonState.Remove();
        }
    }

    /// <summary>
    ///     A process id is reused after its owner exits. The daemon was already running when it
    ///     wrote its record, so a process that started later is somebody else's.
    /// </summary>
    internal static bool IsRecordedDaemon(
        DaemonStateFile state,
        string processName,
        DateTimeOffset processStartedAt) =>
        (string.Equals(processName, RtProcessName, StringComparison.OrdinalIgnoreCase)
         || string.Equals(processName, DotnetProcessName, StringComparison.OrdinalIgnoreCase))
        && processStartedAt <= state.StartedAt;

    private static Process? Open(DaemonStateFile state)
    {
        Process? process = null;
        try
        {
            process = Process.GetProcessById(state.Pid);
            if (!process.HasExited && IsRecordedDaemon(state, process.ProcessName, process.StartTime))
            {
                return process;
            }
        }
        catch (Exception exception) when (exception is ArgumentException
                                              or InvalidOperationException
                                              or Win32Exception
                                              or NotSupportedException)
        {
            // It has exited, or it belongs to someone else.
        }

        process?.Dispose();
        return null;
    }
}
