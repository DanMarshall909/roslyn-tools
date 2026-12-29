using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using RoslynTools.Core;
using RoslynTools.Core.CommandDescriptors;
using RoslynTools.Daemon.Rpc;
using RoslynTools.Mcp;
using RoslynTools.Mcp.Tools;
using Shouldly;

namespace RoslynTools.Tests.Mcp.Daemon;

/// <summary>
///     Only the daemon may hold a loaded workspace while it is enabled, so the MCP host must send
///     it every command that needs one and must never run such a command itself.
/// </summary>
public sealed class DaemonRoutingTests
{
    private static readonly string RepositoryRoot = FindRepoRoot();

    [Theory]
    [InlineData("describe", """{"symbol":"Example.Widget"}""", true)]
    [InlineData("check", "{}", false)]
    [InlineData("remove_unused_usings", "{}", false)]
    public async Task Workspace_command_runs_once_in_the_daemon_for_an_explicit_trust_host(
        string toolName,
        string json,
        bool prefersDaemon)
    {
        using var daemon = DaemonRuntime.UseExperimentOverride(true);
        using var host = new Host(toolName, new McpHostOptions(RepositoryRoot));
        (host.Port.Definition.ExecutionPlacement == CommandExecutionPlacement.DaemonPreferred)
            .ShouldBe(prefersDaemon);

        var result = await host.InvokeAsync(json);

        result.content.ShouldContain(RecordingRpcClient.Refusal);
        host.Rpc.Calls.ShouldHaveSingleItem().CommandName.ShouldBe(toolName);
        host.Rpc.Calls[0].TrustedRepositoryRoot.ShouldBe(RepositoryRoot);
        host.Port.InvocationCount.ShouldBe(0);
    }

    [Theory]
    [InlineData("describe", """{"symbol":"Example.Widget"}""")]
    [InlineData("check", "{}")]
    public async Task Workspace_command_runs_once_in_the_daemon_without_startup_trust(
        string toolName,
        string json)
    {
        using var daemon = DaemonRuntime.UseExperimentOverride(true);
        using var host = new Host(toolName, new McpHostOptions());

        await host.InvokeAsync(json);

        host.Rpc.Calls.ShouldHaveSingleItem().TrustedRepositoryRoot.ShouldBeNull();
        host.Port.InvocationCount.ShouldBe(0);
    }

    [Fact]
    public async Task Mutation_reaches_the_daemon_as_a_preview_by_default()
    {
        using var daemon = DaemonRuntime.UseExperimentOverride(true);
        using var host = new Host("remove_unused_usings", new McpHostOptions(RepositoryRoot));

        await host.InvokeAsync("{}");

        var call = host.Rpc.Calls.ShouldHaveSingleItem();
        call.Arguments.GetProperty("dry-run").GetBoolean().ShouldBeTrue();
        call.Safety.Effect.ShouldBe(CommandEffect.Mutation);
    }

    [Theory]
    [InlineData("prime", "{}")]
    [InlineData("suggest_command", """{"query":"rename a symbol"}""")]
    public async Task Command_without_a_workspace_stays_in_this_process(string toolName, string json)
    {
        using var daemon = DaemonRuntime.UseExperimentOverride(true);
        using var host = new Host(toolName, new McpHostOptions());

        await host.InvokeAsync(json);

        host.Rpc.Calls.ShouldBeEmpty();
        host.Port.InvocationCount.ShouldBe(1);
    }

    /// <summary>It must still answer when the daemon is the part that is broken.</summary>
    [Fact]
    public async Task Installation_check_stays_in_this_process()
    {
        using var daemon = DaemonRuntime.UseExperimentOverride(true);
        using var host = new Host("doctor", new McpHostOptions(RepositoryRoot));

        var result = await host.InvokeAsync("""{"directory":".","installationOnly":true}""");

        host.Rpc.Calls.ShouldBeEmpty();
        host.Port.InvocationCount.ShouldBe(1, result.content);
    }

    [Fact]
    public async Task Disabled_daemon_leaves_workspace_commands_in_this_process()
    {
        using var daemon = DaemonRuntime.UseExperimentOverride(false);
        using var host = new Host("check", new McpHostOptions(RepositoryRoot));

        await host.InvokeAsync("{}");

        host.Rpc.Calls.ShouldBeEmpty();
        host.Port.InvocationCount.ShouldBe(1);
    }

    [Theory]
    [InlineData("describe", """{"symbol":"Example.Widget"}""")]
    [InlineData("check", "{}")]
    [InlineData("remove_unused_usings", "{}")]
    public async Task Unavailable_daemon_is_a_typed_error_and_nothing_runs_here(string toolName, string json)
    {
        using var daemon = DaemonRuntime.UseExperimentOverride(true);
        using var host = new Host(
            toolName,
            new McpHostOptions(RepositoryRoot),
            new DaemonRpcAttempt(DaemonRpcAttemptState.UnavailableBeforeDispatch, null, DispatchStarted: false));

        var result = await host.InvokeAsync(json);

        result.isError.ShouldBeTrue();
        using var error = JsonDocument.Parse(result.content);
        error.RootElement.GetProperty("kind").GetString().ShouldBe(nameof(RtErrorKind.ExternalToolFailure));
        var message = error.RootElement.GetProperty("message").GetString().ShouldNotBeNull();
        message.ShouldContain("shared rt daemon could not be started");
        message.ShouldContain("Nothing ran");
        error.RootElement.GetProperty("context").GetProperty("diagnoseWith").GetString()
            .ShouldBe("rt maintainer daemon logs");
        host.Port.InvocationCount.ShouldBe(0);
    }

    [Fact]
    public async Task Lost_answer_to_a_read_only_command_may_be_asked_for_again()
    {
        using var daemon = DaemonRuntime.UseExperimentOverride(true);
        using var host = new Host(
            "describe",
            new McpHostOptions(RepositoryRoot),
            new DaemonRpcAttempt(DaemonRpcAttemptState.IndeterminateAfterDispatch, null, DispatchStarted: true));

        var result = await host.InvokeAsync("""{"symbol":"Example.Widget"}""");

        result.isError.ShouldBeTrue();
        result.content.ShouldContain("safe to run again");
    }

    [Fact]
    public async Task Lost_response_keeps_the_indeterminate_message()
    {
        using var daemon = DaemonRuntime.UseExperimentOverride(true);
        using var host = new Host(
            "remove_unused_usings",
            new McpHostOptions(RepositoryRoot),
            new DaemonRpcAttempt(DaemonRpcAttemptState.IndeterminateAfterDispatch, null, DispatchStarted: true));

        var result = await host.InvokeAsync("{}");

        result.isError.ShouldBeTrue();
        result.content.ShouldContain("indeterminate");
        host.Rpc.Calls.Count.ShouldBe(1);
        host.Port.InvocationCount.ShouldBe(0);
    }

    [Fact]
    public async Task Invalid_arguments_are_refused_before_the_daemon_is_called()
    {
        using var daemon = DaemonRuntime.UseExperimentOverride(true);
        using var host = new Host("describe", new McpHostOptions(RepositoryRoot));

        var result = await host.InvokeAsync("""{"symbol":42}""");

        result.isError.ShouldBeTrue();
        result.content.ShouldContain(nameof(RtErrorKind.InvalidInput));
        host.Rpc.Calls.ShouldBeEmpty();
        host.Port.InvocationCount.ShouldBe(0);
    }

    [Fact]
    public async Task Semantic_diff_forwards_its_normalised_directory()
    {
        using var daemon = DaemonRuntime.UseExperimentOverride(true);
        using var host = new Host("semantic_diff", new McpHostOptions(RepositoryRoot));
        var directory = Path.Combine(RepositoryRoot, "src", "..", "tests");

        await host.InvokeAsync(JsonSerializer.Serialize(new { directory, from = "HEAD~1" }));

        var call = host.Rpc.Calls.ShouldHaveSingleItem();
        call.Arguments.GetProperty("directory").GetString().ShouldBe(Path.Combine(RepositoryRoot, "tests"));
        call.Arguments.GetProperty("from").GetString().ShouldBe("HEAD~1");
        host.Port.InvocationCount.ShouldBe(0);
    }

    [Theory]
    [InlineData("""{"files":["a.cs","b.cs"]}""", nameof(RtErrorKind.Unsupported))]
    [InlineData("""{"directory":"relative"}""", nameof(RtErrorKind.InvalidInput))]
    public async Task Semantic_diff_refusals_happen_before_the_daemon_is_called(string json, string kind)
    {
        using var daemon = DaemonRuntime.UseExperimentOverride(true);
        using var host = new Host("semantic_diff", new McpHostOptions(RepositoryRoot));

        var result = await host.InvokeAsync(json);

        result.isError.ShouldBeTrue();
        result.content.ShouldContain(kind);
        host.Rpc.Calls.ShouldBeEmpty();
        host.Port.InvocationCount.ShouldBe(0);
    }

    [Fact]
    public async Task Semantic_diff_of_an_untrusted_directory_never_reaches_the_daemon()
    {
        using var daemon = DaemonRuntime.UseExperimentOverride(true);
        using var host = new Host("semantic_diff", new McpHostOptions(RepositoryRoot));

        var result = await host.InvokeAsync(
            JsonSerializer.Serialize(new { directory = Path.GetFullPath(Path.GetTempPath()) }));

        result.content.ShouldContain(nameof(RtErrorKind.TrustRequired));
        host.Rpc.Calls.ShouldBeEmpty();
    }

    [Fact]
    public void Mcp_host_refuses_to_load_a_workspace_while_the_daemon_is_enabled()
    {
        using var daemon = DaemonRuntime.UseExperimentOverride(true);
        using var provider = McpTestHost.CreateProvider();

        var admission = provider.GetRequiredService<IWorkspaceLoadAdmission>();

        admission.ShouldBeOfType<DaemonOnlyEngineAdmission>();
        Should.Throw<InvalidOperationException>(() => admission.EnsureAdmittedAsync());
    }

    private static string FindRepoRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory);
             directory is not null;
             directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "RoslynTools.slnx")))
            {
                return directory.FullName;
            }
        }

        throw new InvalidOperationException("Could not locate RoslynTools.slnx.");
    }

    /// <summary>The real definition of one tool over a port and a daemon that only record calls.</summary>
    private sealed class Host : IDisposable
    {
        private readonly ServiceProvider _provider;
        private readonly McpCommandAdapter _adapter;
        private readonly string _toolName;

        internal Host(string toolName, McpHostOptions options, DaemonRpcAttempt? attempt = null)
        {
            _toolName = toolName;
            using (var production = McpTestHost.CreateProvider())
            {
                production.GetRequiredService<ApplicationCommandCatalog>()
                    .TryGetByToolName(toolName, out var descriptor).ShouldBeTrue();
                Port = new RecordingPort(descriptor.Port!);
            }

            Rpc = new RecordingRpcClient(attempt);
            _provider = McpTestHost.CreateProvider(options, services =>
            {
                services.RemoveAll<ICommandApplicationPort>();
                services.AddSingleton<ICommandApplicationPort>(Port);
                services.AddSingleton<IDaemonRpcClient>(Rpc);
            });
            _adapter = _provider.GetRequiredService<McpCommandAdapter>();
        }

        internal RecordingPort Port { get; }

        internal RecordingRpcClient Rpc { get; }

        internal async Task<ToolResult> InvokeAsync(string json)
        {
            using var arguments = JsonDocument.Parse(json);
            return await _adapter.InvokeAsync(_toolName, arguments.RootElement);
        }

        public void Dispose() => _provider.Dispose();
    }

    private sealed class RecordingPort(ICommandApplicationPort production) : ICommandApplicationPort
    {
        internal int InvocationCount { get; private set; }

        public ApplicationCommandDefinition Definition { get; } = production.Definition;

        public Type RequestType { get; } = production.RequestType;

        public Type ResponseType { get; } = production.ResponseType;

        public Task<CommandPortResult> InvokeAsync(
            object request,
            CancellationToken cancellationToken = default)
        {
            InvocationCount++;
            return Task.FromResult(CommandPortResult.LegacyFailure("ran locally"));
        }
    }

    private sealed record RpcCall(
        string CommandName,
        JsonElement Arguments,
        CommandSafety Safety,
        string? TrustedRepositoryRoot);

    private sealed class RecordingRpcClient(DaemonRpcAttempt? attempt) : IDaemonRpcClient
    {
        internal const string Refusal = "answered by the daemon";

        internal List<RpcCall> Calls { get; } = [];

        public Task<DaemonRpcAttempt> ExecuteAsync(
            string commandName,
            JsonElement arguments,
            CommandSafety safety,
            CancellationToken cancellationToken = default)
        {
            Calls.Add(new RpcCall(
                commandName, arguments.Clone(), safety, RepositoryTrustContext.TrustedRepositoryRoot));
            return Task.FromResult(attempt ?? new DaemonRpcAttempt(
                DaemonRpcAttemptState.Completed,
                new DaemonRpcResponse(
                    DaemonRpcProtocol.CurrentVersion,
                    "request",
                    Error: new DaemonRpcError(DaemonRpcErrorCodes.CommandFailed, Refusal)),
                DispatchStarted: true));
        }
    }
}
