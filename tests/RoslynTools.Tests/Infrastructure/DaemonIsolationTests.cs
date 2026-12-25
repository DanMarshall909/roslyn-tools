using RoslynTools.Daemon.Rpc;
using Shouldly;

namespace RoslynTools.Tests.Infrastructure;

/// <summary>Guards the developer's own daemon and engine lock against the test run.</summary>
public sealed class DaemonIsolationTests
{
    [Fact]
    public void tests_and_the_processes_they_start_have_the_daemon_switched_off()
    {
        Environment.GetEnvironmentVariable(DaemonRuntime.ExperimentEnvironmentVariable).ShouldBe("0");
        DaemonRuntime.IsDisabled.ShouldBeTrue();
    }

    [Fact]
    public void tests_use_a_state_directory_of_their_own()
    {
        var realState = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".rt");

        Environment.GetEnvironmentVariable(DaemonStatePaths.StateDirectoryEnvironmentVariable)
            .ShouldBe(WorkspaceEnvironmentIsolation.StateDirectory);
        DaemonStatePaths.Directory.ShouldNotBe(realState);
        DaemonStatePaths.PipeName.ShouldNotBe(OperatingSystem.IsWindows()
            ? DaemonStatePaths.CreatePipeName(Environment.UserName, realState)
            : DaemonStatePaths.CreateSocketPath(Environment.UserName, realState));
        Directory.Exists(WorkspaceEnvironmentIsolation.StateDirectory).ShouldBeTrue();
    }
}
