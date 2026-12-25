using System.Text;
using System.Text.Json;
using RoslynTools.Core;
using RoslynTools.Daemon;
using RoslynTools.Daemon.Rpc;
using Shouldly;

namespace RoslynTools.Tests.Daemon;

/// <summary>Drives the real pipe server and client with an operation the test controls.</summary>
public sealed class DaemonConnectionServerTests : IAsyncDisposable
{
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan ShortIdle = TimeSpan.FromMilliseconds(300);
    private static readonly JsonElement NoArguments = JsonSerializer.SerializeToElement(new { });

    private readonly string _pipeName = OperatingSystem.IsWindows()
        ? $"rt-server-test-{Guid.NewGuid():N}"
        : $"/tmp/rt-server-test-{Guid.NewGuid():N}.sock";
    private readonly CancellationTokenSource _shutdown = new();
    private readonly BlockingPort _readOnly = new("slow-read", CommandSafety.ReadOnly);
    private readonly BlockingPort _mutation = new("slow-write", CommandSafety.ReviewByDefault);
    private static readonly TimeSpan HangUpNoticeTime = TimeSpan.FromSeconds(2);
    private readonly UnserializablePort _unserializable = new();
    private readonly DaemonCommandDispatcher _dispatcher;
    private DaemonConnectionServer? _server;
    private Task _running = Task.CompletedTask;

    public DaemonConnectionServerTests() => _dispatcher =
        new DaemonCommandDispatcher([_readOnly, _mutation, _unserializable]);

    [Fact]
    public async Task Many_clients_are_answered_but_only_one_operation_runs_at_a_time()
    {
        const int clientCount = 8;
        Start();
        _readOnly.Release(clientCount);

        var attempts = await Task.WhenAll(Enumerable.Range(0, clientCount)
            .Select(_ => ExecuteAsync(_readOnly))).WaitAsync(TestTimeout);

        attempts.ShouldAllBe(attempt => attempt.Response!.Error == null);
        _readOnly.Started.ShouldBe(clientCount);
        _readOnly.MaximumConcurrent.ShouldBe(1);
    }

    [Fact]
    public async Task A_client_that_hangs_up_before_it_is_accepted_does_not_end_the_daemon()
    {
        Start(onListening: () =>
        {
            using var pipe = DaemonPipes.CreateClient(_pipeName);
            pipe.Connect(TestTimeout);
        });
        _readOnly.Release(1);

        var attempt = await ExecuteAsync(_readOnly).WaitAsync(TestTimeout);

        attempt.Response.ShouldNotBeNull().Error.ShouldBeNull();
    }

    [Fact]
    public async Task A_busy_daemon_still_accepts_connections()
    {
        Start();
        var running = ExecuteAsync(_readOnly);
        await _readOnly.WaitForStartAsync();

        await using var pipe = DaemonPipes.CreateClient(_pipeName);
        await pipe.ConnectAsync(TestTimeout, CancellationToken.None);

        _readOnly.Release(1);
        (await running.WaitAsync(TestTimeout)).State.ShouldBe(DaemonRpcAttemptState.Completed);
    }

    [Fact]
    public async Task Stopping_finishes_the_running_mutation_and_refuses_the_queued_one()
    {
        Start();
        var running = ExecuteAsync(_mutation);
        await _mutation.WaitForStartAsync();
        var queued = ExecuteAsync(_mutation);
        await Task.Delay(ShortIdle);

        await SendStopAsync(_server!.InstanceId);

        var refused = await queued.WaitAsync(TestTimeout);
        refused.Response!.Error!.Code.ShouldBe(DaemonRpcErrorCodes.Draining);
        _running.IsCompleted.ShouldBeFalse();

        _mutation.Release(1);
        (await running.WaitAsync(TestTimeout)).Response!.Error.ShouldBeNull();
        await _running.WaitAsync(TestTimeout);
        _mutation.Started.ShouldBe(1);
    }

    [Fact]
    public async Task A_stopping_daemon_cannot_be_reached_while_it_finishes_its_work()
    {
        Start();
        var running = ExecuteAsync(_mutation);
        await _mutation.WaitForStartAsync();

        await SendStopAsync(_server!.InstanceId);

        await WaitUntilUnreachableAsync();
        _running.IsCompleted.ShouldBeFalse();
        _mutation.Release(1);
        (await running.WaitAsync(TestTimeout)).Response!.Error.ShouldBeNull();
    }

    [Fact]
    public async Task A_mutation_cancelled_while_it_waits_never_runs()
    {
        Start();
        using var client = new CancellationTokenSource();
        var running = ExecuteAsync(_readOnly);
        await _readOnly.WaitForStartAsync();
        var queued = ExecuteAsync(_mutation, client.Token);
        await Task.Delay(ShortIdle);

        await client.CancelAsync();

        await Should.ThrowAsync<OperationCanceledException>(() => queued.WaitAsync(TestTimeout));
        _readOnly.Release(1);
        await running.WaitAsync(TestTimeout);
        _mutation.Started.ShouldBe(0);
    }

    [Fact]
    public async Task A_mutation_whose_client_vanishes_while_it_waits_never_runs()
    {
        Start();
        var running = ExecuteAsync(_readOnly);
        await _readOnly.WaitForStartAsync();
        await SendAndHangUpAsync(_mutation);
        await Task.Delay(HangUpNoticeTime);

        _readOnly.Release(1);
        await running.WaitAsync(TestTimeout);
        _readOnly.Release(1);
        await ExecuteAsync(_readOnly).WaitAsync(TestTimeout);

        _mutation.Started.ShouldBe(0);
    }

    [Fact]
    public async Task A_running_mutation_finishes_and_answers_after_a_cancellation()
    {
        Start();
        using var client = new CancellationTokenSource();
        var running = ExecuteAsync(_mutation, client.Token);
        await _mutation.WaitForStartAsync();

        await client.CancelAsync();
        await Task.Delay(ShortIdle);
        _mutation.Cancelled.IsCompleted.ShouldBeFalse();
        _mutation.Release(1);

        (await running.WaitAsync(TestTimeout)).Response!.Error.ShouldBeNull();
    }

    [Fact]
    public async Task A_running_preview_stops_when_it_is_cancelled()
    {
        Start();
        using var client = new CancellationTokenSource();
        var running = ExecuteAsync(
            _mutation, JsonSerializer.SerializeToElement(new { DryRun = true }), client.Token);
        await _mutation.WaitForStartAsync();

        await client.CancelAsync();

        await Should.ThrowAsync<OperationCanceledException>(() => running.WaitAsync(TestTimeout));
        await _mutation.Cancelled.WaitAsync(TestTimeout);
    }

    [Fact]
    public async Task A_result_that_cannot_be_returned_is_reported_as_work_that_ran()
    {
        Start();

        var attempt = await new DaemonRpcClient(_pipeName).ExecuteAsync(
            _unserializable.Definition.Name, NoArguments, CommandSafety.ReviewByDefault).WaitAsync(TestTimeout);

        attempt.Response!.Error!.Message.ShouldContain("The command ran, but its result could not be returned");
    }

    [Theory]
    [InlineData("same", DaemonRpcAttemptState.Completed)]
    [InlineData("newer", DaemonRpcAttemptState.OtherBuild)]
    public async Task A_client_uses_only_a_daemon_of_its_own_build(string required, object expected)
    {
        Start(build: "same");
        _readOnly.Release(1);

        var attempt = await new DaemonRpcClient(_pipeName, () => required).ExecuteAsync(
            _readOnly.Definition.Name, NoArguments, CommandSafety.ReadOnly).WaitAsync(TestTimeout);

        attempt.State.ShouldBe(expected);
        attempt.InstanceId.ShouldBe(attempt.DispatchStarted ? null : _server!.InstanceId);
    }

    [Fact]
    public async Task A_stop_meant_for_an_earlier_daemon_is_ignored()
    {
        Start();

        await SendStopAsync("an-earlier-instance");

        _readOnly.Release(1);
        (await ExecuteAsync(_readOnly).WaitAsync(TestTimeout)).Response!.Error.ShouldBeNull();
    }

    [Fact]
    public async Task A_read_only_operation_is_cancelled_when_its_client_leaves()
    {
        Start();
        using var client = new CancellationTokenSource();
        var abandoned = ExecuteAsync(_readOnly, client.Token);
        await _readOnly.WaitForStartAsync();

        await client.CancelAsync();

        await Should.ThrowAsync<OperationCanceledException>(() => abandoned);
        await _readOnly.Cancelled.WaitAsync(TestTimeout);
    }

    [Fact]
    public async Task An_idle_daemon_exits_but_never_while_work_is_running()
    {
        Start(ShortIdle);
        var running = ExecuteAsync(_readOnly);
        await _readOnly.WaitForStartAsync();

        await Task.Delay(ShortIdle * 3);
        _running.IsCompleted.ShouldBeFalse();

        _readOnly.Release(1);
        (await running.WaitAsync(TestTimeout)).Response!.Error.ShouldBeNull();
        await _running.WaitAsync(TestTimeout);
    }

    public async ValueTask DisposeAsync()
    {
        _readOnly.Release(1);
        _mutation.Release(1);
        await _shutdown.CancelAsync();
        await _running.WaitAsync(TestTimeout);
        _server?.Dispose();
        _dispatcher.Dispose();
        _readOnly.Dispose();
        _mutation.Dispose();
        _shutdown.Dispose();
    }

    private void Start(TimeSpan? idleTimeout = null, Action? onListening = null, string? build = null)
    {
        _server = new DaemonConnectionServer(_pipeName, _dispatcher, TextWriter.Null, idleTimeout, build);
        _running = _server.RunAsync(onListening ?? (() => { }), _shutdown.Token);
    }

    private Task<DaemonRpcAttempt> ExecuteAsync(
        BlockingPort port,
        CancellationToken cancellationToken = default) =>
        ExecuteAsync(port, NoArguments, cancellationToken);

    private Task<DaemonRpcAttempt> ExecuteAsync(
        BlockingPort port,
        JsonElement arguments,
        CancellationToken cancellationToken) =>
        new DaemonRpcClient(_pipeName).ExecuteAsync(
            port.Definition.Name, arguments, port.Definition.Safety, cancellationToken);

    private async Task WaitUntilUnreachableAsync()
    {
        using var deadline = new CancellationTokenSource(TestTimeout);
        while (true)
        {
            await using var pipe = DaemonPipes.CreateClient(_pipeName);
            using var attempt = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
            attempt.CancelAfter(ShortIdle);
            try
            {
                await pipe.ConnectAsync(attempt.Token);
            }
            catch (OperationCanceledException) when (!deadline.IsCancellationRequested)
            {
                return;
            }
        }
    }

    private async Task SendAndHangUpAsync(BlockingPort port)
    {
        await using var pipe = DaemonPipes.CreateClient(_pipeName);
        await pipe.ConnectAsync(TestTimeout, CancellationToken.None);
        using var reader = new StreamReader(pipe, new UTF8Encoding(false), leaveOpen: true);
        await reader.ReadLineAsync();
        await using var writer = new StreamWriter(pipe, new UTF8Encoding(false), leaveOpen: true);
        await writer.WriteLineAsync(JsonSerializer.Serialize(
            new DaemonRpcRequest(
                DaemonRpcProtocol.CurrentVersion,
                "hang-up",
                DaemonRpcProtocol.ExecuteCommandMethod,
                port.Definition.Name,
                NoArguments),
            DaemonRpcJson.Options));
        await writer.FlushAsync();
        // Let the daemon read the line before the pipe closes under it.
        await Task.Delay(ShortIdle);
    }

    private async Task SendStopAsync(string instanceId)
    {
        await using var pipe = DaemonPipes.CreateClient(_pipeName);
        await pipe.ConnectAsync(TestTimeout, CancellationToken.None);
        using var reader = new StreamReader(pipe, new UTF8Encoding(false), leaveOpen: true);
        await reader.ReadLineAsync();
        await using var writer = new StreamWriter(pipe, new UTF8Encoding(false), leaveOpen: true);
        await writer.WriteLineAsync(JsonSerializer.Serialize(
            new DaemonRpcRequest(
                DaemonRpcProtocol.CurrentVersion,
                "stop",
                DaemonRpcProtocol.StopMethod,
                instanceId,
                NoArguments),
            DaemonRpcJson.Options));
        await writer.FlushAsync();
        await reader.ReadLineAsync();
    }

    private sealed record Empty;

    private sealed record Change(bool DryRun = false);

    private sealed record Unserializable(IntPtr Handle);

    private static ApplicationCommandDefinition Define(
        string name,
        CommandSafety safety,
        Type request,
        Type response) => new(
        new RtCommandInfo(name, safety.Effect == CommandEffect.Mutation, true, "test", "Test command.", []),
        request,
        response,
        mcpVisible: true,
        safety,
        CommandExecutionPlacement.InProcess,
        []);

    private sealed class UnserializablePort : CommandApplicationPort<Empty, Unserializable>
    {
        public override ApplicationCommandDefinition Definition { get; } =
            Define("unserializable", CommandSafety.ReviewByDefault, typeof(Empty), typeof(Unserializable));

        public override Task<Result<Unserializable, RtError>> ExecuteAsync(
            Empty request,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<Unserializable, RtError>.Ok(new Unserializable(IntPtr.Zero)));
    }

    private sealed class BlockingPort(string name, CommandSafety safety)
        : CommandApplicationPort<Change, Empty>, IDisposable
    {
        private readonly SemaphoreSlim _started = new(0);
        private readonly SemaphoreSlim _release = new(0);
        private readonly TaskCompletionSource _cancelled = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _concurrent;

        internal int Started { get; private set; }

        internal int MaximumConcurrent { get; private set; }

        internal Task Cancelled => _cancelled.Task;

        public override ApplicationCommandDefinition Definition { get; } =
            Define(name, safety, typeof(Change), typeof(Empty));

        public void Dispose()
        {
            _started.Dispose();
            _release.Dispose();
        }

        internal void Release(int count) => _release.Release(count);

        internal async Task WaitForStartAsync() => (await _started.WaitAsync(TestTimeout)).ShouldBeTrue();

        public override async Task<Result<Empty, RtError>> ExecuteAsync(
            Change request,
            CancellationToken cancellationToken = default)
        {
            Started++;
            MaximumConcurrent = Math.Max(MaximumConcurrent, Interlocked.Increment(ref _concurrent));
            _started.Release();
            try
            {
                await _release.WaitAsync(cancellationToken);
                await Task.Yield();
                return Result<Empty, RtError>.Ok(new Empty());
            }
            catch (OperationCanceledException)
            {
                _cancelled.TrySetResult();
                throw;
            }
            finally
            {
                Interlocked.Decrement(ref _concurrent);
            }
        }
    }
}
