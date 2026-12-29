using System.Text;
using System.Text.Json;
using RoslynTools.Daemon;
using RoslynTools.Daemon.Rpc;
using Shouldly;

namespace RoslynTools.Tests.Daemon;

/// <summary>Only the current typed protocol can stop the daemon or run anything in it.</summary>
public sealed class DaemonLegacyControlTests
{
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(30);

    [Theory]
    [InlineData("""{"requestId":"old","args":["stop"],"gitState":{"head":"unknown","dirty":false}}""")]
    [InlineData("""{"requestId":"old","args":["inspect","outline"],"gitState":{"head":"unknown","dirty":false}}""")]
    public async Task An_envelope_from_an_older_client_is_refused_and_leaves_the_daemon_running(string envelope)
    {
        using var deadline = new CancellationTokenSource(TestTimeout);
        await using var daemon = RunningDaemon.Start(deadline.Token);

        var refused = await daemon.SendAsync(envelope);

        (refused is null || refused.Error is not null).ShouldBeTrue("nothing may run for an unknown envelope");
        // An answered request proves that the server is still accepting connections.
        (await daemon.SendAsync(StopRequest(instanceId: "an earlier daemon"))).ShouldNotBeNull();
        daemon.Running.IsCompleted.ShouldBeFalse();
    }

    [Fact]
    public async Task A_typed_stop_request_ends_the_daemon()
    {
        using var deadline = new CancellationTokenSource(TestTimeout);
        await using var daemon = RunningDaemon.Start(deadline.Token);

        var acknowledged = await daemon.SendAsync(StopRequest(instanceId: string.Empty));

        acknowledged.ShouldNotBeNull().Error.ShouldBeNull();
        await daemon.Running.WaitAsync(deadline.Token);
    }

    [Fact]
    public async Task A_stop_request_for_a_replaced_instance_leaves_the_daemon_running()
    {
        using var deadline = new CancellationTokenSource(TestTimeout);
        await using var daemon = RunningDaemon.Start(deadline.Token);

        await daemon.SendAsync(StopRequest(instanceId: "an earlier daemon"));

        // A second answer proves that the server is still accepting connections.
        (await daemon.SendAsync(StopRequest(instanceId: "an earlier daemon"))).ShouldNotBeNull();
        daemon.Running.IsCompleted.ShouldBeFalse();
    }

    private static string StopRequest(string instanceId) => JsonSerializer.Serialize(
        new DaemonRpcRequest(
            DaemonRpcProtocol.CurrentVersion,
            "stop",
            DaemonRpcProtocol.StopMethod,
            instanceId,
            JsonSerializer.SerializeToElement(new { })),
        DaemonRpcJson.Options);

    private sealed class RunningDaemon : IAsyncDisposable
    {
        private readonly string _pipeName = $"rt-control-test-{Guid.NewGuid():N}";
        private readonly DaemonCommandDispatcher _dispatcher = new([]);
        private readonly CancellationTokenSource _shutdown;
        private readonly DaemonConnectionServer _server;
        private readonly CancellationToken _deadline;

        private RunningDaemon(CancellationToken deadline)
        {
            _deadline = deadline;
            _shutdown = CancellationTokenSource.CreateLinkedTokenSource(deadline);
            _server = new DaemonConnectionServer(_pipeName, _dispatcher, TextWriter.Null, idleTimeout: null);
            Running = _server.RunAsync(() => { }, _shutdown.Token);
        }

        internal Task Running { get; }

        internal static RunningDaemon Start(CancellationToken deadline) => new(deadline);

        internal async Task<DaemonRpcResponse?> SendAsync(string line)
        {
            await using var pipe = DaemonPipes.CreateClient(_pipeName);
            await pipe.ConnectAsync(_deadline);
            using var reader = new StreamReader(pipe, DaemonEncoding.NoBom, leaveOpen: true);
            (await reader.ReadLineAsync(_deadline)).ShouldNotBeNull("the daemon must greet first");
            await pipe.WriteAsync(Encoding.UTF8.GetBytes(line + "\n"), _deadline);
            var response = await reader.ReadLineAsync(_deadline);
            return response is null
                ? null
                : JsonSerializer.Deserialize<DaemonRpcResponse>(response, DaemonRpcJson.Options);
        }

        public async ValueTask DisposeAsync()
        {
            await _shutdown.CancelAsync();
            await Running;
            _server.Dispose();
            _dispatcher.Dispose();
            _shutdown.Dispose();
        }
    }
}
