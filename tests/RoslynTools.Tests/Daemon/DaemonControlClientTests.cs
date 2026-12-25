using RoslynTools.Core;
using RoslynTools.Daemon;
using RoslynTools.Daemon.Rpc;
using Shouldly;

namespace RoslynTools.Tests.Daemon;

public sealed class DaemonControlClientTests
{
    private const int DaemonPid = 4242;
    private static readonly TimeSpan Immediately = TimeSpan.Zero;
    private static readonly TimeSpan Short = TimeSpan.FromMilliseconds(200);
    private static readonly TimeSpan Never = TimeSpan.FromMinutes(1);
    private static readonly DateTimeOffset StartedAt = new(2026, 1, 2, 3, 4, 5, TimeSpan.Zero);

    [Fact]
    public async Task Stop_returns_only_when_the_daemon_process_has_gone()
    {
        var world = new FakeWorld { Reachable = true, Alive = true, EngineHeld = true };
        world.OnStopRequested = () => world.Reachable = false;

        var stopping = CreateClient(world, notice: Never).StopAsync();
        await Task.Delay(Short);
        stopping.IsCompleted.ShouldBeFalse("the daemon has acknowledged but is still working");
        world.Exit();

        (await stopping).ShouldBe(DaemonStopOutcome.Stopped);
        world.StopRequests.ShouldBe([null]);
        world.Kills.ShouldBe(0);
    }

    [Fact]
    public async Task Stop_waits_for_the_process_when_its_record_goes_first()
    {
        var world = new FakeWorld { Reachable = true, Alive = true, EngineHeld = true };
        world.OnStopRequested = () =>
        {
            world.Reachable = false;
            world.Recorded = false;
        };

        var stopping = CreateClient(world, notice: Never).StopAsync();
        await Task.Delay(Short);
        stopping.IsCompleted.ShouldBeFalse("the daemon removes its record before it exits");
        world.Exit();

        (await stopping).ShouldBe(DaemonStopOutcome.Stopped);
    }

    [Fact]
    public async Task Stop_ends_when_the_lock_is_free_even_if_the_process_still_looks_alive()
    {
        var world = new FakeWorld { Reachable = true, Alive = true, EngineHeld = true };
        world.OnStopRequested = () =>
        {
            world.Reachable = false;
            world.EngineHeld = false;
        };

        (await CreateClient(world, notice: Never).StopAsync().WaitAsync(Never))
            .ShouldBe(DaemonStopOutcome.Stopped);
    }

    [Fact]
    public async Task Stop_says_that_the_daemon_is_finishing_when_that_takes_a_while()
    {
        var world = new FakeWorld { Reachable = true, Alive = true, EngineHeld = true };
        world.OnStopRequested = () => world.Reachable = false;
        var console = new CapturingConsole(onLog: world.Exit);
        using var capture = RtConsole.UseConsole(console);

        var outcome = await CreateClient(world, notice: Immediately).StopAsync();

        outcome.ShouldBe(DaemonStopOutcome.Stopped);
        console.Messages.ShouldHaveSingleItem().ShouldContain("finishing its current work");
    }

    [Fact]
    public async Task Stop_waits_for_the_engine_lock_when_the_daemon_process_is_unknown()
    {
        var world = new FakeWorld { Reachable = true, Recorded = false, EngineHeld = true };
        world.OnStopRequested = () => world.Reachable = false;

        var stopping = CreateClient(world, notice: Never).StopAsync();
        await Task.Delay(Short);
        stopping.IsCompleted.ShouldBeFalse();
        world.EngineHeld = false;

        (await stopping).ShouldBe(DaemonStopOutcome.Stopped);
    }

    [Fact]
    public async Task Stop_kills_a_daemon_that_keeps_listening_but_does_not_honour_the_request()
    {
        var world = new FakeWorld { Reachable = true, Alive = true, EngineHeld = true };

        var outcome = await CreateClient(world, notice: Never, answer: Short).StopAsync();

        outcome.ShouldBe(DaemonStopOutcome.Killed);
        world.Kills.ShouldBe(1);
    }

    [Fact]
    public async Task Stop_lets_a_daemon_that_has_already_stopped_listening_finish_before_killing_it()
    {
        var world = new FakeWorld { Reachable = false, Alive = true, EngineHeld = true };

        var stopping = CreateClient(world, notice: Never, finish: Never).StopAsync();
        await Task.Delay(Short);
        world.Exit();

        (await stopping).ShouldBe(DaemonStopOutcome.Stopped);
        world.Kills.ShouldBe(0);
    }

    [Fact]
    public async Task Stop_kills_a_silent_daemon_after_the_time_allowed_for_finishing()
    {
        var world = new FakeWorld { Reachable = false, Alive = true, EngineHeld = true };

        var outcome = await CreateClient(world, notice: Never, finish: Short).StopAsync();

        outcome.ShouldBe(DaemonStopOutcome.Killed);
        world.Kills.ShouldBe(1);
    }

    [Fact]
    public async Task Stop_reports_an_unresponsive_daemon_that_it_cannot_identify()
    {
        var world = new FakeWorld { Reachable = true, Recorded = false, EngineHeld = true };

        var outcome = await CreateClient(world, notice: Never, answer: Short).StopAsync();

        outcome.ShouldBe(DaemonStopOutcome.Unresponsive);
        world.Kills.ShouldBe(0);
    }

    [Theory]
    [InlineData(false, nameof(DaemonStopOutcome.NotRunning))]
    [InlineData(true, nameof(DaemonStopOutcome.EngineInUse))]
    public async Task Stop_without_a_daemon_asks_nobody_and_kills_nothing(bool engineHeld, string expected)
    {
        var world = new FakeWorld { Recorded = false, EngineHeld = engineHeld };

        var outcome = await CreateClient(world, notice: Never).StopAsync();

        outcome.ToString().ShouldBe(expected);
        world.StopRequests.ShouldBeEmpty();
        world.Kills.ShouldBe(0);
    }

    [Fact]
    public async Task Start_leaves_a_running_daemon_alone()
    {
        var world = new FakeWorld { Reachable = true };

        (await CreateClient(world, notice: Never).StartAsync()).ShouldBe(DaemonStartOutcome.AlreadyRunning);

        world.Starts.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(true, nameof(DaemonStartOutcome.Ready))]
    [InlineData(false, nameof(DaemonStartOutcome.Failed))]
    public async Task Start_reports_ready_only_when_the_launcher_reached_the_daemon(bool started, string expected)
    {
        var world = new FakeWorld { StartSucceeds = started };

        (await CreateClient(world, notice: Never).StartAsync()).ToString().ShouldBe(expected);

        // The daemon runs in its own directory, so the caller's SDK must be named.
        world.Starts.ShouldBe([Directory.GetCurrentDirectory()]);
    }

    [Theory]
    [InlineData("rt", -1, true)]
    [InlineData("RT", -1, true)]
    [InlineData("dotnet", -1, true)]
    [InlineData("rt", 1, false)]
    [InlineData("notepad", -1, false)]
    public void Only_the_rt_process_that_wrote_the_state_file_is_taken_for_the_daemon(
        string processName,
        int startedSecondsAfterTheRecord,
        bool expected)
    {
        LocalDaemonProbe.IsRecordedDaemon(
            State(),
            processName,
            StartedAt.AddSeconds(startedSecondsAfterTheRecord)).ShouldBe(expected);
    }

    private static DaemonStateFile State() =>
        new(DaemonPid, "pipe", null, null, false, null, StartedAt, "version");

    private static DaemonClient CreateClient(
        FakeWorld world,
        TimeSpan notice,
        TimeSpan? answer = null,
        TimeSpan? finish = null) =>
        new(world, world, new DaemonControlTiming(notice, answer ?? Never, finish ?? Never));

    private sealed class FakeWorld : IDaemonLauncher, IDaemonProbe
    {
        private volatile bool _alive;
        private volatile bool _engineHeld;
        private volatile bool _reachable;
        private volatile bool _recorded = true;

        internal bool Recorded { get => _recorded; set => _recorded = value; }
        internal bool Alive { get => _alive; set => _alive = value; }
        internal bool EngineHeld { get => _engineHeld; set => _engineHeld = value; }
        internal bool Reachable { get => _reachable; set => _reachable = value; }
        internal bool StartSucceeds { get; init; }
        internal Action OnStopRequested { get; set; } = () => { };
        internal List<string?> StopRequests { get; } = [];
        internal List<string?> Starts { get; } = [];
        internal int Kills { get; private set; }

        internal void Exit()
        {
            Reachable = false;
            Alive = false;
            EngineHeld = false;
        }

        public Task<bool> EnsureStartedAsync(
            string? sdkDirectory = null,
            CancellationToken cancellationToken = default)
        {
            Starts.Add(sdkDirectory);
            return Task.FromResult(StartSucceeds);
        }

        public Task RequestStopAsync(string? instanceId, CancellationToken cancellationToken = default)
        {
            StopRequests.Add(instanceId);
            OnStopRequested();
            return Task.CompletedTask;
        }

        public Task<bool> IsReachableAsync(CancellationToken cancellationToken) => Task.FromResult(Reachable);

        public bool IsEngineHeld() => EngineHeld;

        public DaemonStateFile? FindDaemon() => Recorded && Alive ? State() : null;

        public bool IsRunning(DaemonStateFile daemon) => Alive;

        public Task<bool> KillAsync(DaemonStateFile daemon, CancellationToken cancellationToken)
        {
            daemon.Pid.ShouldBe(DaemonPid);
            Kills++;
            Exit();
            return Task.FromResult(true);
        }

        public void ForgetStoppedDaemon()
        {
        }
    }

    private sealed class CapturingConsole(Action onLog) : IRtConsole
    {
        internal List<string> Messages { get; } = [];
        public bool IsOutputRedirected => true;

        public void Log(RtLogLevel level, string template, object?[] args)
        {
            Messages.Add(RtConsole.RenderTemplate(template, args));
            onLog();
        }

        public void WriteLine(RtOutputContext context, string message = "", ConsoleColor? color = null)
        {
        }

        public void Write(RtOutputContext context, string message, ConsoleColor? color = null)
        {
        }
    }
}
