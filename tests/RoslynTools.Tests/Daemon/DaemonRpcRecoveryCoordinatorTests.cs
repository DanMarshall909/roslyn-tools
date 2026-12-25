using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using RoslynTools.Core;
using RoslynTools.Daemon.Rpc;
using RoslynTools.Services;
using Shouldly;

namespace RoslynTools.Tests.Daemon;

public sealed class DaemonRpcRecoveryCoordinatorTests
{
    private static readonly JsonElement Arguments = JsonSerializer.SerializeToElement(new { value = 1 });

    [Fact]
    public async Task Unavailable_before_dispatch_starts_and_retries_once()
    {
        var response = CompletedResponse();
        var rpc = new StubRpcClient(
            new DaemonRpcAttempt(DaemonRpcAttemptState.UnavailableBeforeDispatch, null, DispatchStarted: false),
            new DaemonRpcAttempt(DaemonRpcAttemptState.Completed, response, DispatchStarted: true));
        var launcher = new StubLauncher(started: true);
        var recovery = new DaemonRpcRecoveryCoordinator(rpc, launcher);

        var result = await recovery.ExecuteAsync(
            OutlineCommandDefinition.Definition,
            Arguments,
            CancellationToken.None);

        result.Response.ShouldBeSameAs(response);
        result.ShouldFallback.ShouldBeFalse();
        result.LastAttempt.State.ShouldBe(DaemonRpcAttemptState.Completed);
        rpc.CallCount.ShouldBe(2);
        launcher.CallCount.ShouldBe(1);
    }

    [Fact]
    public async Task Disabled_auto_start_uses_a_reachable_daemon_but_does_not_spawn_one()
    {
        var rpc = new StubRpcClient(
            new DaemonRpcAttempt(
                DaemonRpcAttemptState.UnavailableBeforeDispatch,
                null,
                DispatchStarted: false));
        var launcher = new StubLauncher(started: true);
        var recovery = new DaemonRpcRecoveryCoordinator(rpc, launcher, autoStart: false);

        var result = await recovery.ExecuteAsync(
            OutlineCommandDefinition.Definition,
            Arguments,
            CancellationToken.None);

        result.Response.ShouldBeNull();
        result.ShouldFallback.ShouldBeTrue();
        rpc.CallCount.ShouldBe(1);
        launcher.CallCount.ShouldBe(0);
    }

    [Fact]
    public async Task Mutation_runs_in_the_daemon()
    {
        var response = CompletedResponse();
        var rpc = new StubRpcClient(Unavailable(), Completed(response));
        var launcher = new StubLauncher(started: true);

        var result = await new DaemonRpcRecoveryCoordinator(rpc, launcher).ExecuteAsync(
            AddDependencyCommandDefinition.Definition,
            Arguments);

        result.Response.ShouldBeSameAs(response);
        result.ShouldFallback.ShouldBeFalse();
        launcher.CallCount.ShouldBe(1);
    }

    [Fact]
    public async Task Mutation_with_a_lost_response_is_never_resent_or_run_elsewhere()
    {
        var rpc = new StubRpcClient(
            new DaemonRpcAttempt(
                DaemonRpcAttemptState.IndeterminateAfterDispatch, null, DispatchStarted: true),
            Completed(CompletedResponse()));
        var launcher = new StubLauncher(started: true);

        var result = await new DaemonRpcRecoveryCoordinator(rpc, launcher).ExecuteAsync(
            AddDependencyCommandDefinition.Definition,
            Arguments);

        result.Response.ShouldBeNull();
        result.ShouldFallback.ShouldBeFalse();
        rpc.CallCount.ShouldBe(1);
        launcher.CallCount.ShouldBe(0);
    }

    [Fact]
    public async Task Failed_startup_reports_that_the_request_never_ran()
    {
        var rpc = new StubRpcClient(Unavailable());
        var launcher = new StubLauncher(started: false);

        var result = await new DaemonRpcRecoveryCoordinator(rpc, launcher).ExecuteAsync(
            AddDependencyCommandDefinition.Definition,
            Arguments);

        result.Response.ShouldBeNull();
        result.ShouldFallback.ShouldBeTrue();
        rpc.CallCount.ShouldBe(1);
        launcher.CallCount.ShouldBe(1);
    }

    [Fact]
    public async Task A_daemon_bound_to_another_sdk_is_replaced_for_the_requested_directory()
    {
        var response = CompletedResponse();
        var rpc = new StubRpcClient(
            Completed(Refused(DaemonRpcErrorCodes.CommandFailed, new Dictionary<string, string>
            {
                ["requestedDirectory"] = "D:/other",
                ["requestedMsBuildPath"] = "sdk-a",
                ["daemonRestartRequired"] = "true"
            })),
            Completed(response));
        var launcher = new StubLauncher(started: true);

        var result = await new DaemonRpcRecoveryCoordinator(rpc, launcher).ExecuteAsync(
            OutlineCommandDefinition.Definition,
            Arguments);

        result.Response.ShouldBeSameAs(response);
        launcher.StoppedInstances.ShouldBe([InstanceId]);
        launcher.SdkDirectories.ShouldBe(["D:/other"]);
    }

    [Fact]
    public async Task An_sdk_no_daemon_can_select_is_reported_without_a_restart()
    {
        var refusal = Refused(DaemonRpcErrorCodes.CommandFailed, new Dictionary<string, string>
        {
            ["daemonRestartRequired"] = "true"
        });
        var rpc = new StubRpcClient(Completed(refusal));
        var launcher = new StubLauncher(started: true);

        var result = await new DaemonRpcRecoveryCoordinator(rpc, launcher).ExecuteAsync(
            OutlineCommandDefinition.Definition,
            Arguments);

        result.Response.ShouldBeSameAs(refusal);
        launcher.CallCount.ShouldBe(0);
        launcher.StoppedInstances.ShouldBeEmpty();
    }

    [Fact]
    public async Task A_request_refused_by_a_stopping_daemon_is_sent_to_the_next_one()
    {
        var response = CompletedResponse();
        var rpc = new StubRpcClient(
            Completed(Refused(DaemonRpcErrorCodes.Draining)),
            Completed(response));
        var launcher = new StubLauncher(started: true);

        var result = await new DaemonRpcRecoveryCoordinator(rpc, launcher).ExecuteAsync(
            AddDependencyCommandDefinition.Definition,
            Arguments);

        result.Response.ShouldBeSameAs(response);
        launcher.CallCount.ShouldBe(1);
    }

    [Fact]
    public async Task A_daemon_of_another_build_is_replaced_before_it_gets_the_request()
    {
        var response = CompletedResponse();
        var rpc = new StubRpcClient(OtherBuild(), Completed(response));
        var launcher = new StubLauncher(started: true);

        var result = await new DaemonRpcRecoveryCoordinator(rpc, launcher).ExecuteAsync(
            AddDependencyCommandDefinition.Definition,
            Arguments);

        result.Response.ShouldBeSameAs(response);
        launcher.StoppedInstances.ShouldBe([InstanceId]);
        launcher.CallCount.ShouldBe(1);
    }

    [Theory]
    [InlineData(true, "different build")]
    [InlineData(false, "rt maintainer daemon start")]
    public async Task Without_auto_start_the_reason_says_what_to_do(bool otherBuild, string expected)
    {
        var launcher = new StubLauncher(started: true);

        var result = await new DaemonRpcRecoveryCoordinator(
            new StubRpcClient(otherBuild ? OtherBuild() : Unavailable()), launcher, autoStart: false).ExecuteAsync(
            OutlineCommandDefinition.Definition,
            Arguments);

        result.ShouldFallback.ShouldBeTrue();
        result.UnavailableReason.ShouldNotBeNull().ShouldContain(expected);
        launcher.StoppedInstances.ShouldBeEmpty();
    }

    [Fact]
    public async Task A_host_without_rt_beside_it_says_so()
    {
        var result = await new DaemonRpcRecoveryCoordinator(
            new StubRpcClient(Unavailable()), new LauncherWithoutRt()).ExecuteAsync(
            OutlineCommandDefinition.Definition,
            Arguments);

        result.ShouldFallback.ShouldBeTrue();
        result.UnavailableReason.ShouldNotBeNull().ShouldContain("the same folder");
    }

    [Fact]
    public async Task A_daemon_that_never_becomes_usable_ends_in_an_answer()
    {
        var rpc = new StubRpcClient(Enumerable
            .Repeat(Unavailable(), DaemonRpcRecoveryCoordinator.MaximumStarts + 1)
            .ToArray());
        var launcher = new StubLauncher(started: true);

        var result = await new DaemonRpcRecoveryCoordinator(rpc, launcher).ExecuteAsync(
            OutlineCommandDefinition.Definition,
            Arguments);

        result.ShouldFallback.ShouldBeTrue();
        launcher.CallCount.ShouldBe(DaemonRpcRecoveryCoordinator.MaximumStarts);
    }

    [Fact]
    public async Task Client_reports_a_connection_closed_before_the_greeting_as_never_dispatched()
    {
        var pipeName = $"rt-recovery-test-{Guid.NewGuid():N}";
        await using var server = DaemonPipes.CreateServer(pipeName);
        var serverTask = Task.Run(async () =>
        {
            await server.WaitForConnectionAsync();
            server.Disconnect();
        });

        var attempt = await new DaemonRpcClient(pipeName).ExecuteAsync(
            "outline", Arguments, CommandSafety.ReviewByDefault);
        await serverTask;

        attempt.State.ShouldBe(DaemonRpcAttemptState.UnavailableBeforeDispatch);
    }

    [Fact]
    public async Task Read_only_indeterminate_attempt_never_retries_or_falls_back()
    {
        var rpc = new StubRpcClient(
            new DaemonRpcAttempt(
                DaemonRpcAttemptState.IndeterminateAfterDispatch,
                null,
                DispatchStarted: true),
            new DaemonRpcAttempt(
                DaemonRpcAttemptState.UnavailableBeforeDispatch,
                null,
                DispatchStarted: false));
        var launcher = new StubLauncher(started: true);
        var recovery = new DaemonRpcRecoveryCoordinator(rpc, launcher);

        var result = await recovery.ExecuteAsync(
            OutlineCommandDefinition.Definition,
            Arguments,
            CancellationToken.None);

        result.Response.ShouldBeNull();
        result.ShouldFallback.ShouldBeFalse();
        result.LastAttempt.State.ShouldBe(DaemonRpcAttemptState.IndeterminateAfterDispatch);
        rpc.CallCount.ShouldBe(1);
        launcher.CallCount.ShouldBe(0);
    }

    [Fact]
    public async Task Caller_cancellation_is_not_converted_into_recovery_or_fallback()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var rpc = new CancellingRpcClient();
        var launcher = new StubLauncher(started: true);
        var recovery = new DaemonRpcRecoveryCoordinator(rpc, launcher);

        await Should.ThrowAsync<OperationCanceledException>(() => recovery.ExecuteAsync(
            OutlineCommandDefinition.Definition,
            Arguments,
            cancellation.Token));

        launcher.CallCount.ShouldBe(0);
    }

    [Fact]
    public void Mutation_cancellation_after_dispatch_is_not_reported_as_clean_cancellation()
    {
        DaemonRpcClient.ShouldPreserveCallerCancellation(
                dispatchStarted: true,
                CommandSafety.ReviewByDefault)
            .ShouldBeFalse();
        DaemonRpcClient.ShouldPreserveCallerCancellation(
                dispatchStarted: false,
                CommandSafety.ReviewByDefault)
            .ShouldBeTrue();
        DaemonRpcClient.ShouldPreserveCallerCancellation(
                dispatchStarted: true,
                CommandSafety.ReadOnly)
            .ShouldBeTrue();
    }

    [Fact]
    public void Attempt_states_encode_whether_dispatch_may_have_happened()
    {
        new DaemonRpcAttempt(
                DaemonRpcAttemptState.UnavailableBeforeDispatch,
                null,
                DispatchStarted: false)
            .DispatchStarted.ShouldBeFalse();
        new DaemonRpcAttempt(
                DaemonRpcAttemptState.IndeterminateAfterDispatch,
                null,
                DispatchStarted: true)
            .DispatchStarted.ShouldBeTrue();
        new DaemonRpcAttempt(
                DaemonRpcAttemptState.Completed,
                CompletedResponse(),
                DispatchStarted: true)
            .DispatchStarted.ShouldBeTrue();
    }

    [Fact]
    public async Task Client_marks_a_lost_response_after_writing_as_indeterminate()
    {
        var pipeName = $"rt-recovery-test-{Guid.NewGuid():N}";
        await using var server = new NamedPipeServerStream(
            pipeName,
            PipeDirection.InOut,
            1,
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous);
        var serverTask = Task.Run(async () =>
        {
            await server.WaitForConnectionAsync();
            await SendGreetingAsync(server);
            using var reader = new StreamReader(server, new UTF8Encoding(false), leaveOpen: true);
            (await reader.ReadLineAsync()).ShouldNotBeNull();
            server.Disconnect();
        });
        var client = new DaemonRpcClient(pipeName);

        var attempt = await client.ExecuteAsync(
            "outline",
            Arguments,
            CommandSafety.ReadOnly);
        await serverTask;

        attempt.State.ShouldBe(DaemonRpcAttemptState.IndeterminateAfterDispatch);
        attempt.DispatchStarted.ShouldBeTrue();
        attempt.Response.ShouldBeNull();
    }

    [Fact]
    public async Task Client_marks_a_malformed_response_after_writing_as_indeterminate()
    {
        var pipeName = $"rt-recovery-test-{Guid.NewGuid():N}";
        await using var server = new NamedPipeServerStream(
            pipeName,
            PipeDirection.InOut,
            1,
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous);
        var serverTask = Task.Run(async () =>
        {
            await server.WaitForConnectionAsync();
            await SendGreetingAsync(server);
            using var reader = new StreamReader(server, new UTF8Encoding(false), leaveOpen: true);
            (await reader.ReadLineAsync()).ShouldNotBeNull();
            await using var writer = new StreamWriter(server, new UTF8Encoding(false), leaveOpen: true)
            {
                AutoFlush = true
            };
            await writer.WriteLineAsync("not-json");
        });
        var client = new DaemonRpcClient(pipeName);

        var attempt = await client.ExecuteAsync(
            "outline",
            Arguments,
            CommandSafety.ReadOnly);
        await serverTask;

        attempt.State.ShouldBe(DaemonRpcAttemptState.IndeterminateAfterDispatch);
        attempt.DispatchStarted.ShouldBeTrue();
        attempt.Response.ShouldBeNull();
    }

    private const string InstanceId = "instance";

    private static async Task SendGreetingAsync(Stream pipe)
    {
        await using var writer = new StreamWriter(pipe, new UTF8Encoding(false), leaveOpen: true);
        await writer.WriteLineAsync(JsonSerializer.Serialize(
            new DaemonGreeting(DaemonRpcProtocol.CurrentVersion, InstanceId), DaemonRpcJson.Options));
    }

    private static DaemonRpcAttempt Unavailable() => new(
        DaemonRpcAttemptState.UnavailableBeforeDispatch, null, DispatchStarted: false);

    private static DaemonRpcAttempt OtherBuild() => new(
        DaemonRpcAttemptState.OtherBuild, null, DispatchStarted: false)
    { InstanceId = InstanceId };

    private static DaemonRpcAttempt Completed(DaemonRpcResponse response) => new(
        DaemonRpcAttemptState.Completed, response, DispatchStarted: true);

    private static DaemonRpcResponse Refused(string code, IReadOnlyDictionary<string, string>? context = null) =>
        new(
            DaemonRpcProtocol.CurrentVersion,
            "request",
            Error: new DaemonRpcError(code, "refused", RtErrorKind.ExternalToolFailure, context),
            InstanceId: InstanceId);

    private static DaemonRpcResponse CompletedResponse() => new(
        DaemonRpcProtocol.CurrentVersion,
        "request",
        JsonSerializer.SerializeToElement(new { value = 42 }));

    private sealed class StubRpcClient(params DaemonRpcAttempt[] attempts) : IDaemonRpcClient
    {
        private readonly Queue<DaemonRpcAttempt> _attempts = new(attempts);

        internal int CallCount { get; private set; }

        public Task<DaemonRpcAttempt> ExecuteAsync(
            string commandName,
            JsonElement arguments,
            CommandSafety safety,
            CancellationToken cancellationToken = default)
        {
            CallCount++;
            return Task.FromResult(_attempts.Dequeue());
        }
    }

    private sealed class CancellingRpcClient : IDaemonRpcClient
    {
        public Task<DaemonRpcAttempt> ExecuteAsync(
            string commandName,
            JsonElement arguments,
            CommandSafety safety,
            CancellationToken cancellationToken = default) =>
            Task.FromCanceled<DaemonRpcAttempt>(cancellationToken);
    }

    private sealed class LauncherWithoutRt : IDaemonLauncher
    {
        public Task<bool> EnsureStartedAsync(
            string? sdkDirectory = null,
            CancellationToken cancellationToken = default) =>
            throw DaemonExecutableMissingException.LookedIn(["here"]);
    }

    private sealed class StubLauncher(bool started) : IDaemonLauncher
    {
        internal int CallCount { get; private set; }

        public Task<bool> EnsureStartedAsync(string? sdkDirectory = null, CancellationToken cancellationToken = default)
        {
            CallCount++;
            SdkDirectories.Add(sdkDirectory);
            return Task.FromResult(started);
        }

        internal List<string?> SdkDirectories { get; } = [];

        internal List<string?> StoppedInstances { get; } = [];

        public Task RequestStopAsync(string? instanceId, CancellationToken cancellationToken = default)
        {
            StoppedInstances.Add(instanceId);
            return Task.CompletedTask;
        }
    }
}
