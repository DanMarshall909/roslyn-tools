using System.Diagnostics;
using RoslynTools.Core;

namespace RoslynTools.Daemon.Rpc;

/// <summary>
///     Lets a short-lived host load a workspace itself. The running daemon finishes its accepted
///     work and stops first, and this process then owns the engine until it exits.
/// </summary>
internal sealed class ExclusiveEngineAdmission(IDaemonLauncher daemon, TimeSpan waitLimit)
    : IWorkspaceLoadAdmission, IDisposable
{
    public ExclusiveEngineAdmission(IDaemonLauncher daemon)
        : this(daemon, EngineUnavailableException.DefaultWaitLimit)
    {
    }

    /// <summary>How long a silent wait is acceptable before the user is told what it is for.</summary>
    internal static readonly TimeSpan WaitNoticeDelay = TimeSpan.FromSeconds(2);

    private readonly SemaphoreSlim _gate = new(1, 1);
    private ExclusiveFileLease? _lease;

    public async Task EnsureAdmittedAsync(CancellationToken cancellationToken = default)
    {
        if (DaemonRuntime.IsDisabled)
        {
            return;
        }

        await _gate.WaitAsync(cancellationToken);
        try
        {
            _lease ??= await TakeOverAsync(cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<ExclusiveFileLease> TakeOverAsync(CancellationToken cancellationToken)
    {
        var waited = Stopwatch.StartNew();
        var noticeGiven = false;
        return await ExclusiveFileLease.AcquireAsync(
            DaemonStatePaths.EngineLockFile,
            waitLimit,
            async token =>
            {
                if (!noticeGiven && waited.Elapsed >= WaitNoticeDelay)
                {
                    noticeGiven = true;
                    RtLog.Warning("Waiting for another rt process to finish with its workspace.");
                }

                await daemon.RequestStopAsync(instanceId: null, token);
            },
            cancellationToken);
    }

    public void Dispose()
    {
        _lease?.Dispose();
        _gate.Dispose();
    }
}

/// <summary>Refuses every load in a long-lived client host while the daemon owns the engine.</summary>
internal sealed class DaemonOnlyEngineAdmission : IWorkspaceLoadAdmission
{
    public Task EnsureAdmittedAsync(CancellationToken cancellationToken = default) =>
        DaemonRuntime.IsDisabled
            ? Task.CompletedTask
            : throw new InvalidOperationException(
                "This host must not load a workspace while the shared rt daemon is enabled.");
}
