using RoslynTools.Daemon.Rpc;
using Shouldly;

namespace RoslynTools.Tests.Infrastructure;

/// <summary>Runs the real start, status and stop commands against a daemon of the test's own.</summary>
public sealed class DaemonCliJourneyTests
{
    // Long enough for a slow start, short enough that a failed test leaves nothing behind.
    private const string IdleTimeoutSeconds = "120";
    private static readonly TimeSpan CommandTimeout = TimeSpan.FromSeconds(90);

    [Fact]
    public async Task start_status_and_stop_manage_one_real_daemon()
    {
        var state = Directory.CreateTempSubdirectory("rt-daemon-journey-").FullName;
        var environment = new Dictionary<string, string?>
        {
            [DaemonRuntime.ExperimentEnvironmentVariable] = "1",
            [DaemonStatePaths.StateDirectoryEnvironmentVariable] = state,
            [DaemonLaunchOptions.IdleTimeoutEnvironmentVariable] = IdleTimeoutSeconds
        };
        var engineLock = Path.Combine(state, Path.GetFileName(DaemonStatePaths.EngineLockFile));

        try
        {
            (await RunAsync("status")).ShouldContain("STOPPED");

            (await RunAsync("start")).ShouldContain("Daemon ready");
            ExclusiveFileLease.IsHeld(engineLock).ShouldBeTrue();
            (await RunAsync("status")).ShouldContain("RUNNING");
            (await RunAsync("start")).ShouldContain("already running");

            (await RunAsync("stop")).ShouldContain("Daemon stopped");
            ExclusiveFileLease.IsHeld(engineLock).ShouldBeFalse("stop must wait for the process to exit");
            (await RunAsync("stop")).ShouldContain("No daemon running");
        }
        finally
        {
            await RunAsync("stop");
            TestDirectories.DeleteRecursive(state);
        }

        async Task<string> RunAsync(string verb)
        {
            var result = await RtCliHost.RunAsync($"maintainer daemon {verb}", environment: environment)
                .WaitAsync(CommandTimeout);
            result.ExitCode.ShouldBe(0, result.Stderr);
            return result.Stdout + result.Stderr;
        }
    }
}
