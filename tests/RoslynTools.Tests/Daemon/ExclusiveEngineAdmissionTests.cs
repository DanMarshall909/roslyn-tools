using RoslynTools.Core;
using RoslynTools.Daemon.Rpc;
using Shouldly;

namespace RoslynTools.Tests.Daemon;

/// <summary>
///     Uses the test process's own state directory, so the lock here is the one every rt process
///     of this run would use. The tests in this class run one after another.
/// </summary>
public sealed class ExclusiveEngineAdmissionTests
{
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(60);

    [Fact]
    public async Task A_load_stops_the_daemon_and_then_owns_the_engine_until_the_host_exits()
    {
        using var enabled = DaemonRuntime.UseExperimentOverride(true);
        using var deadline = new CancellationTokenSource(TestTimeout);
        var daemon = new HoldingDaemon(releaseAfter: TimeSpan.Zero);

        using (var admission = new ExclusiveEngineAdmission(daemon))
        {
            await admission.EnsureAdmittedAsync(deadline.Token);
            await admission.EnsureAdmittedAsync(deadline.Token);

            daemon.StopRequests.ShouldBe(1);
            ExclusiveFileLease.IsHeld(DaemonStatePaths.EngineLockFile).ShouldBeTrue();
        }

        ExclusiveFileLease.IsHeld(DaemonStatePaths.EngineLockFile).ShouldBeFalse();
    }

    [Fact]
    public async Task A_long_wait_is_explained_once()
    {
        using var enabled = DaemonRuntime.UseExperimentOverride(true);
        using var deadline = new CancellationTokenSource(TestTimeout);
        var daemon = new HoldingDaemon(ExclusiveEngineAdmission.WaitNoticeDelay * 2);
        var logger = new RecordingLogger();
        using var logging = RtLog.UseLogger(logger);
        using var admission = new ExclusiveEngineAdmission(daemon);

        await admission.EnsureAdmittedAsync(deadline.Token);

        logger.Messages.ShouldHaveSingleItem().ShouldContain("Waiting for another rt process");
    }

    [Fact]
    public async Task A_load_gives_up_when_the_engine_is_never_released()
    {
        using var enabled = DaemonRuntime.UseExperimentOverride(true);
        using var owner = ExclusiveFileLease.TryAcquire(DaemonStatePaths.EngineLockFile);
        using var admission = new ExclusiveEngineAdmission(
            new HoldingDaemon(TestTimeout), waitLimit: TimeSpan.Zero);

        await Should.ThrowAsync<EngineUnavailableException>(() => admission.EnsureAdmittedAsync());
    }

    [Fact]
    public async Task Nothing_is_locked_while_the_daemon_is_switched_off()
    {
        using var disabled = DaemonRuntime.UseExperimentOverride(false);
        using var admission = new ExclusiveEngineAdmission(new HoldingDaemon(TimeSpan.Zero));

        await admission.EnsureAdmittedAsync();

        ExclusiveFileLease.IsHeld(DaemonStatePaths.EngineLockFile).ShouldBeFalse();
    }

    [Fact]
    public async Task A_client_only_host_may_never_load_while_the_daemon_is_on()
    {
        var admission = new DaemonOnlyEngineAdmission();
        using (DaemonRuntime.UseExperimentOverride(true))
        {
            await Should.ThrowAsync<InvalidOperationException>(
                async () => await admission.EnsureAdmittedAsync());
        }

        using (DaemonRuntime.UseExperimentOverride(false))
        {
            await admission.EnsureAdmittedAsync();
        }
    }

    /// <summary>Holds the engine like a running daemon, and gives it up when asked long enough.</summary>
    private sealed class HoldingDaemon(TimeSpan releaseAfter) : IDaemonLauncher
    {
        private readonly DateTime _releaseAt = DateTime.UtcNow + releaseAfter;
        private ExclusiveFileLease? _engine = DaemonRuntime.IsDisabled
            ? null
            : ExclusiveFileLease.TryAcquire(DaemonStatePaths.EngineLockFile);

        internal int StopRequests { get; private set; }

        public Task RequestStopAsync(string? instanceId, CancellationToken cancellationToken = default)
        {
            StopRequests++;
            if (DateTime.UtcNow >= _releaseAt)
            {
                _engine?.Dispose();
                _engine = null;
            }

            return Task.CompletedTask;
        }

        public Task<bool> EnsureStartedAsync(
            string? sdkDirectory = null,
            CancellationToken cancellationToken = default) => Task.FromResult(false);
    }

    private sealed class RecordingLogger : IRtLogger
    {
        internal List<string> Messages { get; } = [];

        public void Log(RtLogLevel level, string message) => Messages.Add(message);
    }
}
