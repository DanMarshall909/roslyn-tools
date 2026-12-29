using System.Globalization;
using System.Runtime.InteropServices;
using RoslynTools.Daemon.Rpc;
using RoslynTools.Tests.Infrastructure;
using Shouldly;

namespace RoslynTools.Tests.Daemon;

/// <summary>Starts a real daemon by hand and checks that what ends its starter cannot reach it.</summary>
public sealed class DaemonSessionProcessTests
{
    // Long enough for a slow machine, short enough that a failed test leaves nothing behind.
    private const string IdleTimeoutSeconds = "120";
    private const string DaemonStarted = "daemon starting PID ";
    private static readonly TimeSpan JourneyTimeout = TimeSpan.FromMinutes(5);

    [Fact]
    public async Task A_daemon_started_by_hand_leads_its_own_session_and_serves_a_later_command()
    {
        // Windows has no sessions of this kind: a job or a console owns its processes there.
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var root = Directory.CreateTempSubdirectory("rt-daemon-session-").FullName;
        var state = Path.Combine(root, "state");
        var repository = SingleEngineProcessTests.CreateRepository(root);
        var solution = Path.Combine(repository, "App.slnx");
        var environment = new Dictionary<string, string?>
        {
            [DaemonRuntime.ExperimentEnvironmentVariable] = "1",
            [DaemonStatePaths.StateDirectoryEnvironmentVariable] = state,
            [DaemonLaunchOptions.IdleTimeoutEnvironmentVariable] = IdleTimeoutSeconds
        };

        try
        {
            var start = await RunAsync("maintainer daemon start");
            start.ExitCode.ShouldBe(0, start.Stderr);

            // Ctrl+C, a closed terminal and an agent ending a finished command all signal the
            // starter's session or process group. A session leader belongs to neither.
            var daemon = StartedDaemons(state).ShouldHaveSingleItem();
            getsid(daemon).ShouldBe(
                daemon,
                "a daemon left in its starter's session ends with that terminal or process group");

            var search = await RunAsync(
                $"inspect search-symbols Widget --solution \"{solution}\" --trust-repository");
            search.ExitCode.ShouldBe(0, search.Stderr);
            search.Stdout.ShouldContain("Widget");
            StartedDaemons(state).ShouldBe(
                new[] { daemon },
                "the command must use the daemon that was started by hand");

            var stop = await RunAsync("maintainer daemon stop");
            (stop.Stdout + stop.Stderr).ShouldContain("Daemon stopped");
        }
        finally
        {
            await RunAsync("maintainer daemon stop");
            TestDirectories.DeleteRecursive(root);
        }

        Task<CommandResult> RunAsync(string arguments) =>
            RtCliHost.RunAsync(arguments, repository, environment).WaitAsync(JourneyTimeout);
    }

    private static int[] StartedDaemons(string state)
    {
        using var log = new StreamReader(new FileStream(
            Path.Combine(state, "daemon.log"), FileMode.Open, FileAccess.Read, FileShare.ReadWrite));
        return log.ReadToEnd()
            .Split('\n')
            .Where(line => line.Contains(DaemonStarted, StringComparison.Ordinal))
            .Select(line => line[(line.IndexOf(DaemonStarted, StringComparison.Ordinal) + DaemonStarted.Length)..])
            .Select(processId => int.Parse(processId.Trim(), CultureInfo.InvariantCulture))
            .ToArray();
    }

    [DllImport("libc", SetLastError = true)]
    private static extern int getsid(int processId);
}
