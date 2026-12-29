using System.Text.Json;
using RoslynTools.Core;
using RoslynTools.Daemon.Rpc;
using RoslynTools.Services;
using RoslynTools.Services.SemanticDiff;
using Shouldly;

namespace RoslynTools.Tests.Daemon;

public sealed class DaemonCommandDispatcherTests
{
    [Fact]
    public void Rpc_json_accepts_the_public_string_enum_shape()
    {
        var request = JsonSerializer.Deserialize<RelationshipsRequest>(
            """{"symbol":"Project1.Class1","mode":"References"}""",
            DaemonRpcJson.RequestOptions);

        request.ShouldNotBeNull();
        request.Mode.ShouldBe(RelationshipMode.References);
    }

    [Fact]
    public async Task Execute_deserializes_and_invokes_the_typed_application_port()
    {
        var port = new EchoPort();
        var dispatcher = new DaemonCommandDispatcher([port]);
        using var payload = JsonDocument.Parse("""{"value":"hello"}""");
        var request = new DaemonRpcRequest(
            DaemonRpcProtocol.CurrentVersion,
            "request-1",
            DaemonRpcProtocol.ExecuteCommandMethod,
            "echo",
            payload.RootElement.Clone());

        var response = await dispatcher.ExecuteAsync(request);

        response.Error.ShouldBeNull();
        response.Result.ShouldNotBeNull();
        response.Result.Value.GetProperty("data").GetProperty("value").GetString().ShouldBe("HELLO");
        response.Result.Value.GetProperty("suggestedTools").GetArrayLength().ShouldBe(0);
        port.InvocationCount.ShouldBe(1);
    }

    [Fact]
    public async Task Execute_rejects_unknown_commands_as_structured_errors()
    {
        var dispatcher = new DaemonCommandDispatcher([]);
        using var payload = JsonDocument.Parse("{}");

        var response = await dispatcher.ExecuteAsync(new DaemonRpcRequest(
            DaemonRpcProtocol.CurrentVersion,
            "request-2",
            DaemonRpcProtocol.ExecuteCommandMethod,
            "missing",
            payload.RootElement.Clone()));

        response.Result.ShouldBeNull();
        response.Error.ShouldNotBeNull();
        response.Error.Code.ShouldBe(DaemonRpcErrorCodes.CommandNotFound);
    }

    [Theory]
    [InlineData("files")]
    [InlineData("git")]
    [InlineData("malformed")]
    public async Task Execute_rejects_in_process_ports_before_request_or_workspace_admission(
        string requestMode)
    {
        var repositoryRoot = FindRepoRoot();
        using var trust = new TemporaryTrustRegistry("in-process-port");
        trust.Registry.Add(repositoryRoot).IsOk.ShouldBeTrue();
        var port = new EchoPort("semantic-diff", CommandExecutionPlacement.InProcess);
        var compatibility = new FixedSdkContextGuard(error: null);
        var dispatcher = new DaemonCommandDispatcher([port], trust.Registry, compatibility);
        var solution = Path.Combine(repositoryRoot, "RoslynTools.slnx");
        var outsideFile = Path.Combine(Path.GetTempPath(), "outside.cs");
        var arguments = requestMode switch
        {
            "files" => JsonSerializer.SerializeToElement(new
            {
                value = "hello",
                solution,
                files = new[] { outsideFile, outsideFile }
            }),
            "git" => JsonSerializer.SerializeToElement(new
            {
                value = "hello",
                solution,
                directory = Path.GetTempPath(),
                @from = "HEAD~1",
                to = "HEAD"
            }),
            _ => JsonSerializer.SerializeToElement("not an object")
        };

        var response = await dispatcher.ExecuteAsync(new DaemonRpcRequest(
            DaemonRpcProtocol.CurrentVersion,
            $"request-in-process-{requestMode}",
            DaemonRpcProtocol.ExecuteCommandMethod,
            "semantic_diff",
            arguments,
            repositoryRoot));

        response.Result.ShouldBeNull();
        response.Error.ShouldNotBeNull();
        response.Error.Code.ShouldBe(DaemonRpcErrorCodes.CommandNotFound);
        port.InvocationCount.ShouldBe(0);
        compatibility.CheckedDirectory.ShouldBeNull();
    }

    [Fact]
    public async Task Execute_runs_an_in_process_port_that_mcp_exposes()
    {
        var port = new EchoPort("echo", CommandExecutionPlacement.InProcess, mcpVisible: true);
        using var dispatcher = new DaemonCommandDispatcher([port]);

        var response = await dispatcher.ExecuteAsync(EchoRequestFor(new { value = "hello" }));

        response.Error.ShouldBeNull();
        port.InvocationCount.ShouldBe(1);
    }

    [Fact]
    public async Task Execute_honours_the_trusted_root_sent_with_one_request()
    {
        using var trust = new TemporaryTrustRegistry("request-root");
        var port = new EchoPort();
        var compatibility = new FixedSdkContextGuard(error: null);
        using var dispatcher = new DaemonCommandDispatcher([port], trust.Registry, compatibility);
        var root = FindRepoRoot();

        var response = await dispatcher.ExecuteAsync(
            EchoRequestFor(new { value = "hello", solution = "RoslynTools.slnx" }, root));

        response.Error.ShouldBeNull();
        port.InvocationCount.ShouldBe(1);
        compatibility.CheckedDirectory.ShouldBe(root);
        RepositoryTrustContext.TrustedRepositoryRoot.ShouldBeNull();
    }

    [Fact]
    public async Task Execute_rejects_a_solution_outside_the_trusted_root_sent_with_the_request()
    {
        using var trust = new TemporaryTrustRegistry("outside-root");
        var port = new EchoPort();
        using var dispatcher = new DaemonCommandDispatcher(
            [port], trust.Registry, new FixedSdkContextGuard(error: null));
        var root = FindRepoRoot();
        var outside = Path.Combine(Path.GetDirectoryName(root)!, "elsewhere", "App.slnx");

        var response = await dispatcher.ExecuteAsync(
            EchoRequestFor(new { value = "hello", solution = outside }, root));

        response.Error.ShouldNotBeNull().Kind.ShouldBe(RtErrorKind.TrustRequired);
        port.InvocationCount.ShouldBe(0);
    }

    [Fact]
    public async Task Execute_enters_and_leaves_the_client_directory_around_one_operation()
    {
        var context = new RecordingProcessContext();
        using var dispatcher = new DaemonCommandDispatcher([new EchoPort()], processContext: context);

        await dispatcher.ExecuteAsync(
            EchoRequestFor(new { value = "hello" }) with { WorkingDirectory = "client" });

        context.Events.ShouldBe(["enter client", "leave"]);
    }

    [Fact]
    public async Task Execute_never_compares_files_named_by_a_client()
    {
        var port = new SemanticDiffPort();
        using var dispatcher = new DaemonCommandDispatcher([port]);

        var response = await dispatcher.ExecuteAsync(
            EchoRequestFor(new SemanticDiffOperationRequest(Files: ["a.cs", "b.cs"])) with { CommandName = "semantic_diff" });

        response.Error.ShouldNotBeNull().Code.ShouldBe(DaemonRpcErrorCodes.InvalidArguments);
        port.InvocationCount.ShouldBe(0);
    }

    private sealed class SemanticDiffPort : CommandApplicationPort<SemanticDiffOperationRequest, EchoResponse>
    {
        internal int InvocationCount { get; private set; }

        public override ApplicationCommandDefinition Definition { get; } = new(
            new RtCommandInfo("semantic-diff", false, true, "test", "Test command.", []),
            typeof(SemanticDiffOperationRequest),
            typeof(EchoResponse),
            mcpVisible: true,
            CommandSafety.ReadOnly,
            CommandExecutionPlacement.InProcess,
            []);

        public override Task<Result<EchoResponse, RtError>> ExecuteAsync(
            SemanticDiffOperationRequest request,
            CancellationToken cancellationToken = default)
        {
            InvocationCount++;
            return Task.FromResult(Result<EchoResponse, RtError>.Ok(new EchoResponse("compared")));
        }
    }

    private static DaemonRpcRequest EchoRequestFor(object arguments, string? trustedRoot = null) => new(
        DaemonRpcProtocol.CurrentVersion,
        "request-echo",
        DaemonRpcProtocol.ExecuteCommandMethod,
        "echo",
        JsonSerializer.SerializeToElement(arguments),
        TrustedRepositoryRoot: trustedRoot);

    private sealed class RecordingProcessContext : IDaemonProcessContext, IDisposable
    {
        internal List<string> Events { get; } = [];

        public IDisposable Enter(string? workingDirectory)
        {
            Events.Add($"enter {workingDirectory}");
            return this;
        }

        public void Dispose() => Events.Add("leave");
    }

    [Fact]
    public async Task Execute_rejects_incompatible_protocol_versions_before_dispatch()
    {
        var port = new EchoPort();
        var dispatcher = new DaemonCommandDispatcher([port]);
        using var payload = JsonDocument.Parse("{}");

        var response = await dispatcher.ExecuteAsync(new DaemonRpcRequest(
            999,
            "request-3",
            DaemonRpcProtocol.ExecuteCommandMethod,
            "echo",
            payload.RootElement.Clone()));

        response.Error.ShouldNotBeNull();
        response.Error.Code.ShouldBe(DaemonRpcErrorCodes.IncompatibleProtocol);
        port.InvocationCount.ShouldBe(0);
    }

    [Fact]
    public async Task Execute_adds_application_owned_follow_on_tools_before_any_adapter_renders()
    {
        var port = new EchoPort("outline");
        var dispatcher = new DaemonCommandDispatcher([port]);
        using var payload = JsonDocument.Parse("""{"value":"hello"}""");

        var response = await dispatcher.ExecuteAsync(new DaemonRpcRequest(
            DaemonRpcProtocol.CurrentVersion,
            "request-4",
            DaemonRpcProtocol.ExecuteCommandMethod,
            "outline",
            payload.RootElement.Clone()));

        response.Error.ShouldBeNull();
        response.Result.ShouldNotBeNull();
        response.Result!.Value.GetProperty("suggestedTools").GetArrayLength().ShouldBe(2);
        response.Result.Value.GetProperty("suggestedTools")[0]
            .GetProperty("toolName").GetString().ShouldBe("describe");
    }

    [Fact]
    public async Task Execute_matches_underscore_daemon_tool_names_to_dashed_port_names()
    {
        var port = new EchoPort("add-dependency");
        var dispatcher = new DaemonCommandDispatcher([port]);
        using var payload = JsonDocument.Parse("""{"value":"hello"}""");

        var response = await dispatcher.ExecuteAsync(new DaemonRpcRequest(
            DaemonRpcProtocol.CurrentVersion,
            "request-5",
            DaemonRpcProtocol.ExecuteCommandMethod,
            AddDependencyCommandDefinition.Name,
            payload.RootElement.Clone()));

        response.Error.ShouldBeNull();
        port.InvocationCount.ShouldBe(1);
        response.Result!.Value.GetProperty("suggestedTools").GetArrayLength().ShouldBe(2);
    }

    [Fact]
    public async Task Execute_never_changes_process_working_directory_for_a_request()
    {
        var originalWorkingDirectory = Directory.GetCurrentDirectory();
        var port = new WorkingDirectoryPort();
        var dispatcher = new DaemonCommandDispatcher([port]);
        using var payload = JsonDocument.Parse("{}");

        var response = await dispatcher.ExecuteAsync(new DaemonRpcRequest(
            DaemonRpcProtocol.CurrentVersion,
            "request-working-directory",
            DaemonRpcProtocol.ExecuteCommandMethod,
            "working-directory",
            payload.RootElement.Clone(),
            Path.GetTempPath()));

        response.Error.ShouldBeNull();
        port.ObservedWorkingDirectory.ShouldBe(originalWorkingDirectory);
        Directory.GetCurrentDirectory().ShouldBe(originalWorkingDirectory);
    }

    [Fact]
    public async Task Execute_returns_workspace_io_failures_as_command_errors()
    {
        var dispatcher = new DaemonCommandDispatcher([new IoFailurePort()]);
        using var payload = JsonDocument.Parse("{}");

        var response = await dispatcher.ExecuteAsync(new DaemonRpcRequest(
            DaemonRpcProtocol.CurrentVersion,
            "request-io-failure",
            DaemonRpcProtocol.ExecuteCommandMethod,
            "io-failure",
            payload.RootElement.Clone()));

        response.Result.ShouldBeNull();
        response.Error.ShouldNotBeNull();
        response.Error.Code.ShouldBe(DaemonRpcErrorCodes.CommandFailed);
        response.Error.Message.ShouldBe("missing solution");
    }

    [Fact]
    public async Task Execute_answers_even_when_a_command_fails_unexpectedly()
    {
        var dispatcher = new DaemonCommandDispatcher([new IoFailurePort(new KeyNotFoundException("no such key"))]);
        using var payload = JsonDocument.Parse("{}");

        var response = await dispatcher.ExecuteAsync(new DaemonRpcRequest(
            DaemonRpcProtocol.CurrentVersion,
            "request-unexpected",
            DaemonRpcProtocol.ExecuteCommandMethod,
            "io-failure",
            payload.RootElement.Clone()));

        response.Error.ShouldNotBeNull().Code.ShouldBe(DaemonRpcErrorCodes.CommandFailed);
        response.Error.Message.ShouldContain("KeyNotFoundException: no such key");
    }

    [Fact]
    public async Task Execute_allows_installation_only_doctor_without_trust_or_sdk_admission()
    {
        using var trust = new TemporaryTrustRegistry("installation-doctor");
        var port = new InstallationDoctorPort();
        var compatibility = new FixedSdkContextGuard(error: null);
        var dispatcher = new DaemonCommandDispatcher([port], trust.Registry, compatibility);
        using var payload = JsonDocument.Parse(JsonSerializer.Serialize(new
        {
            directory = Path.GetTempPath(),
            installationOnly = true
        }));

        var response = await dispatcher.ExecuteAsync(new DaemonRpcRequest(
            DaemonRpcProtocol.CurrentVersion,
            "request-installation-doctor",
            DaemonRpcProtocol.ExecuteCommandMethod,
            DoctorCommandDefinition.Info.Name,
            payload.RootElement.Clone()));

        response.Error.ShouldBeNull();
        port.InvocationCount.ShouldBe(1);
        compatibility.CheckedDirectory.ShouldBeNull();
    }

    [Fact]
    public async Task Execute_enters_persistent_trust_scope_inside_the_daemon_process()
    {
        var registryDirectory = Path.Combine(
            Path.GetTempPath(),
            $"rt-daemon-trust-{Guid.NewGuid():N}");
        try
        {
            var repositoryRoot = FindRepoRoot();
            var registry = new RepositoryTrustRegistry(
                Path.Combine(registryDirectory, "repository-trust.json"));
            registry.Add(repositoryRoot).IsOk.ShouldBeTrue();
            var dispatcher = new DaemonCommandDispatcher([new TrustProbePort()], registry);
            using var payload = JsonDocument.Parse(JsonSerializer.Serialize(new
            {
                path = Path.Combine(repositoryRoot, "RoslynTools.slnx")
            }));

            var response = await dispatcher.ExecuteAsync(new DaemonRpcRequest(
                DaemonRpcProtocol.CurrentVersion,
                "request-persistent-trust",
                DaemonRpcProtocol.ExecuteCommandMethod,
                "trust-probe",
                payload.RootElement.Clone()));

            response.Error.ShouldBeNull();
            response.Result!.Value.GetProperty("data").GetProperty("trusted")
                .GetBoolean().ShouldBeTrue();
            RepositoryTrustContext.IsExplicitlyTrusted.ShouldBeFalse();
        }
        finally
        {
            if (Directory.Exists(registryDirectory))
                TestDirectories.DeleteRecursive(registryDirectory);
        }
    }

    [Fact]
    public async Task Execute_rejects_an_incompatible_solution_sdk_before_port_invocation()
    {
        var port = new EchoPort();
        var compatibility = new FixedSdkContextGuard(new RtError(
            RtErrorKind.ExternalToolFailure,
            "Requested SDK differs from the daemon MSBuild SDK; restart the daemon.",
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["daemonRestartRequired"] = "true"
            }));
        var dispatcher = new DaemonCommandDispatcher(
            [port],
            trustRegistry: null,
            sdkContextGuard: compatibility);
        // The dispatcher requires fully qualified paths, which need a drive on Windows.
        var root = OperatingSystem.IsWindows() ? @"C:\" : "/";
        var repository = Path.Combine(root, "repo");
        using var payload = JsonDocument.Parse(JsonSerializer.Serialize(new
        {
            value = "hello",
            solution = Path.Combine(repository, "App.slnx")
        }));

        var response = await dispatcher.ExecuteAsync(new DaemonRpcRequest(
            DaemonRpcProtocol.CurrentVersion,
            "request-incompatible-sdk",
            DaemonRpcProtocol.ExecuteCommandMethod,
            "echo",
            payload.RootElement.Clone(),
            Path.Combine(root, "caller")));

        response.Result.ShouldBeNull();
        response.Error.ShouldNotBeNull();
        response.Error.Code.ShouldBe(DaemonRpcErrorCodes.CommandFailed);
        response.Error.Message.ShouldContain("restart", Case.Insensitive);
        response.Error.Context.ShouldNotBeNull();
        response.Error.Context["daemonRestartRequired"].ShouldBe("true");
        port.InvocationCount.ShouldBe(0);
        compatibility.CheckedDirectory.ShouldBe(repository);
    }

    [Fact]
    public async Task Execute_rejects_an_untrusted_persistent_solution_before_sdk_inspection()
    {
        var port = new EchoPort();
        var compatibility = new FixedSdkContextGuard(error: null);
        using var registryFixture = new TemporaryTrustRegistry("untrusted");
        var dispatcher = new DaemonCommandDispatcher(
            [port],
            registryFixture.Registry,
            compatibility);
        var solution = Path.Combine(FindRepoRoot(), "RoslynTools.slnx");
        using var payload = JsonDocument.Parse(JsonSerializer.Serialize(new
        {
            value = "hello",
            solution
        }));

        var response = await dispatcher.ExecuteAsync(new DaemonRpcRequest(
            DaemonRpcProtocol.CurrentVersion,
            "request-untrusted-persistent",
            DaemonRpcProtocol.ExecuteCommandMethod,
            "echo",
            payload.RootElement.Clone(),
            FindRepoRoot()));

        response.Result.ShouldBeNull();
        response.Error.ShouldNotBeNull();
        response.Error.Code.ShouldBe(DaemonRpcErrorCodes.CommandFailed);
        response.Error.Kind.ShouldBe(RtErrorKind.TrustRequired);
        response.Error.Context.ShouldNotBeNull();
        response.Error.Context["solution"].ShouldBe(solution);
        response.Error.Context["grantThrough"].ShouldContain("rt trust add");
        response.Error.Context["grantThrough"].ShouldContain("invocation-scoped");
        port.InvocationCount.ShouldBe(0);
        compatibility.CheckedDirectory.ShouldBeNull();
    }

    [Fact]
    public async Task Execute_rejects_a_relative_solution_in_a_multi_repository_daemon()
    {
        var repositoryRoot = FindRepoRoot();
        var port = new EchoPort();
        var compatibility = new FixedSdkContextGuard(error: null);
        var dispatcher = new DaemonCommandDispatcher(
            [port],
            trustRegistry: null,
            sdkContextGuard: compatibility);
        using var payload = JsonDocument.Parse(
            """{"value":"hello","solution":"RoslynTools.slnx"}""");

        var response = await dispatcher.ExecuteAsync(new DaemonRpcRequest(
            DaemonRpcProtocol.CurrentVersion,
            "request-trusted-relative",
            DaemonRpcProtocol.ExecuteCommandMethod,
            "echo",
            payload.RootElement.Clone(),
            repositoryRoot));

        response.Error.ShouldNotBeNull();
        port.InvocationCount.ShouldBe(0);
        compatibility.CheckedDirectory.ShouldBeNull();
    }

    [Fact]
    public async Task Execute_uses_a_trusted_working_directory_when_solution_is_omitted()
    {
        var repositoryRoot = FindRepoRoot();
        using var registryFixture = new TemporaryTrustRegistry("working-directory");
        var registry = registryFixture.Registry;
        registry.Add(repositoryRoot).IsOk.ShouldBeTrue();
        var port = new EchoPort();
        var compatibility = new FixedSdkContextGuard(error: null);
        var dispatcher = new DaemonCommandDispatcher([port], registry, compatibility);
        using var payload = JsonDocument.Parse("""{"value":"hello"}""");

        var response = await dispatcher.ExecuteAsync(new DaemonRpcRequest(
            DaemonRpcProtocol.CurrentVersion,
            "request-trusted-working-directory",
            DaemonRpcProtocol.ExecuteCommandMethod,
            "echo",
            payload.RootElement.Clone(),
            repositoryRoot));

        response.Error.ShouldBeNull();
        port.InvocationCount.ShouldBe(1);
        compatibility.CheckedDirectory.ShouldBe(repositoryRoot);
    }

    [Fact]
    public async Task Execute_rejects_missing_target_instead_of_using_the_process_directory()
    {
        var port = new EchoPort();
        var compatibility = new FixedSdkContextGuard(error: null);
        var dispatcher = new DaemonCommandDispatcher(
            [port],
            trustRegistry: null,
            sdkContextGuard: compatibility);
        using var payload = JsonDocument.Parse("""{"value":"hello"}""");

        var response = await dispatcher.ExecuteAsync(new DaemonRpcRequest(
            DaemonRpcProtocol.CurrentVersion,
            "request-current-directory",
            DaemonRpcProtocol.ExecuteCommandMethod,
            "echo",
            payload.RootElement.Clone()));

        response.Error.ShouldNotBeNull();
        port.InvocationCount.ShouldBe(0);
        compatibility.CheckedDirectory.ShouldBeNull();
    }

    [Fact]
    public async Task Execute_uses_the_working_directory_when_a_solution_has_no_parent()
    {
        var repositoryRoot = FindRepoRoot();
        var port = new EchoPort();
        var compatibility = new FixedSdkContextGuard(error: null);
        var dispatcher = new DaemonCommandDispatcher(
            [port],
            trustRegistry: null,
            sdkContextGuard: compatibility);
        using var payload = JsonDocument.Parse(JsonSerializer.Serialize(new
        {
            value = "hello",
            solution = Path.GetPathRoot(repositoryRoot)
        }));

        var response = await dispatcher.ExecuteAsync(new DaemonRpcRequest(
            DaemonRpcProtocol.CurrentVersion,
            "request-root-solution",
            DaemonRpcProtocol.ExecuteCommandMethod,
            "echo",
            payload.RootElement.Clone(),
            repositoryRoot));

        response.Error.ShouldBeNull();
        port.InvocationCount.ShouldBe(1);
        compatibility.CheckedDirectory.ShouldBe(repositoryRoot);
    }

    [Fact]
    public async Task Execute_rejects_a_malformed_untrusted_persistent_solution_before_sdk_inspection()
    {
        var port = new EchoPort();
        var compatibility = new FixedSdkContextGuard(error: null);
        using var registryFixture = new TemporaryTrustRegistry("malformed-untrusted");
        var dispatcher = new DaemonCommandDispatcher(
            [port],
            registryFixture.Registry,
            compatibility);
        const string solution = "/repo/\0/App.slnx";
        using var payload = JsonDocument.Parse(JsonSerializer.Serialize(new
        {
            value = "hello",
            solution
        }));

        var response = await dispatcher.ExecuteAsync(new DaemonRpcRequest(
            DaemonRpcProtocol.CurrentVersion,
            "request-malformed-untrusted-persistent",
            DaemonRpcProtocol.ExecuteCommandMethod,
            "echo",
            payload.RootElement.Clone(),
            "/caller"));

        response.Result.ShouldBeNull();
        response.Error.ShouldNotBeNull();
        response.Error.Code.ShouldBe(DaemonRpcErrorCodes.CommandFailed);
        response.Error.Kind.ShouldBe(RtErrorKind.TrustRequired);
        response.Error.Context.ShouldNotBeNull();
        response.Error.Context["solution"].ShouldBe(solution);
        port.InvocationCount.ShouldBe(0);
        compatibility.CheckedDirectory.ShouldBeNull();
    }

    [Fact]
    public async Task Execute_rejects_a_malformed_persistent_working_directory_before_sdk_inspection()
    {
        var port = new EchoPort();
        var compatibility = new FixedSdkContextGuard(error: null);
        using var registryFixture = new TemporaryTrustRegistry("malformed-working-directory");
        var dispatcher = new DaemonCommandDispatcher(
            [port],
            registryFixture.Registry,
            compatibility);
        const string workingDirectory = "/caller\0";
        using var payload = JsonDocument.Parse("""{"value":"hello"}""");

        var response = await dispatcher.ExecuteAsync(new DaemonRpcRequest(
            DaemonRpcProtocol.CurrentVersion,
            "request-malformed-persistent-working-directory",
            DaemonRpcProtocol.ExecuteCommandMethod,
            "echo",
            payload.RootElement.Clone(),
            workingDirectory));

        response.Result.ShouldBeNull();
        response.Error.ShouldNotBeNull();
        response.Error.Kind.ShouldBe(RtErrorKind.TrustRequired);
        response.Error.Context.ShouldNotBeNull();
        response.Error.Context["solution"].ShouldBe(workingDirectory);
        port.InvocationCount.ShouldBe(0);
        compatibility.CheckedDirectory.ShouldBeNull();
    }

    [Fact]
    public async Task Execute_rejects_a_malformed_solution_sdk_context_as_a_structured_error()
    {
        var port = new EchoPort();
        var compatibility = new FixedSdkContextGuard(error: null);
        var dispatcher = new DaemonCommandDispatcher(
            [port],
            trustRegistry: null,
            sdkContextGuard: compatibility);
        using var payload = JsonDocument.Parse(JsonSerializer.Serialize(new
        {
            value = "hello",
            solution = "/repo/\0/App.slnx"
        }));

        var response = await dispatcher.ExecuteAsync(new DaemonRpcRequest(
            DaemonRpcProtocol.CurrentVersion,
            "request-malformed-sdk-context",
            DaemonRpcProtocol.ExecuteCommandMethod,
            "echo",
            payload.RootElement.Clone(),
            "/caller"));

        response.Result.ShouldBeNull();
        response.Error.ShouldNotBeNull();
        response.Error.Code.ShouldBe(DaemonRpcErrorCodes.InvalidArguments);
        port.InvocationCount.ShouldBe(0);
        compatibility.CheckedDirectory.ShouldBeNull();
    }

    [Fact]
    public async Task Typed_port_rejects_the_wrong_request_as_a_structured_boundary_error()
    {
        ICommandApplicationPort port = new EchoPort();

        var result = await port.InvokeAsync(new object());

        result.IsError.ShouldBeTrue();
        result.Value.ShouldBeNull();
        object error = result.Error.ShouldNotBeNull();
        var structuredError = error.ShouldBeOfType<RtError>();
        structuredError.Kind.ShouldBe(RtErrorKind.InvalidInput);
        structuredError.Message.ShouldContain(typeof(EchoRequest).FullName!);
    }

    [Fact]
    public async Task Legacy_ports_are_unavailable_through_daemon_rpc()
    {
        var dispatcher = new DaemonCommandDispatcher(
            [new LegacyEchoPort("make-sealed")]);
        using var payload = JsonDocument.Parse("""{"value":"hello"}""");

        var response = await dispatcher.ExecuteAsync(new DaemonRpcRequest(
            DaemonRpcProtocol.CurrentVersion,
            "legacy-follow-ons",
            DaemonRpcProtocol.ExecuteCommandMethod,
            MakeSealedCommandDefinition.Name,
            payload.RootElement.Clone()));

        response.Result.ShouldBeNull();
        response.Error.ShouldNotBeNull();
        response.Error.Code.ShouldBe(DaemonRpcErrorCodes.CommandNotFound);
    }

    [Fact]
    public void Mutation_definitions_publish_their_typed_transport_contracts()
    {
        var outline = DaemonOwnedCommands.All
            .Single(command => command.Name == OutlineCommandDefinition.Name);
        var addDependency = DaemonOwnedCommands.All
            .Single(command => command.Name == AddDependencyCommandDefinition.Name);
        var makeSealed = DaemonOwnedCommands.All
            .Single(command => command.Name == MakeSealedCommandDefinition.Name);

        outline.SuggestedTools.ShouldBeSameAs(OutlineCommandDefinition.Definition.SuggestedTools);
        addDependency.RequestType.ShouldBe(typeof(AddDependencyRequest));
        addDependency.ResponseType.ShouldBe(typeof(MutationExecutionResult<AddDependencyResult>));
        addDependency.Safety.ShouldBe(CommandSafety.ReviewByDefault);
        addDependency.SuggestedTools.ShouldBeSameAs(AddDependencyCommandDefinition.Definition.SuggestedTools);
        addDependency.SuggestedTools.Select(tool => tool.ToolName)
            .ShouldBe(["describe", "relationships"]);

        makeSealed.RequestType.ShouldBe(typeof(MakeSealedRequest));
        makeSealed.ResponseType.ShouldBe(typeof(MutationExecutionResult<MakeSealedResult>));
        makeSealed.Safety.ShouldBe(CommandSafety.ReviewByDefault);
        makeSealed.SuggestedTools.ShouldBeSameAs(MakeSealedCommandDefinition.Definition.SuggestedTools);
        makeSealed.SuggestedTools.Select(tool => tool.ToolName)
            .ShouldBe(["describe", "relationships"]);
        makeSealed.SuggestedTools[1].WhenToUse.ShouldContain("references mode");
    }

    private sealed record EchoRequest(string Value);

    private sealed record EchoResponse(string Value);

    private sealed record TrustProbeRequest(string Path);

    private sealed record TrustProbeResponse(bool Trusted);

    private sealed class TrustProbePort
        : CommandApplicationPort<TrustProbeRequest, TrustProbeResponse>
    {
        public override ApplicationCommandDefinition Definition { get; } = new(
            new RtCommandInfo(
                "trust-probe",
                false,
                true,
                "test",
                "Test daemon trust scope.",
                []),
            typeof(TrustProbeRequest),
            typeof(TrustProbeResponse),
            mcpVisible: false,
            CommandSafety.ReadOnly,
            CommandExecutionPlacement.DaemonPreferred,
            []);

        public override Task<Result<TrustProbeResponse, RtError>> ExecuteAsync(
            TrustProbeRequest request,
            CancellationToken cancellationToken = default) => Task.FromResult(
            Result<TrustProbeResponse, RtError>.Ok(new TrustProbeResponse(
                RepositoryTrustContext.IsExplicitlyTrustedFor(request.Path))));
    }

    private sealed class EchoPort(
        string commandName = "echo",
        CommandExecutionPlacement placement = CommandExecutionPlacement.DaemonPreferred,
        bool mcpVisible = false)
        : CommandApplicationPort<EchoRequest, EchoResponse>
    {
        public int InvocationCount { get; private set; }

        public override ApplicationCommandDefinition Definition { get; } =
            CreateDefinition(commandName, placement, mcpVisible);

        public override Task<Result<EchoResponse, RtError>> ExecuteAsync(
            EchoRequest request,
            CancellationToken cancellationToken = default)
        {
            InvocationCount++;
            return Task.FromResult(Result<EchoResponse, RtError>.Ok(
                new EchoResponse(request.Value.ToUpperInvariant())));
        }
    }

    private static string FindRepoRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory);
             directory is not null;
             directory = directory.Parent)
            if (File.Exists(Path.Combine(directory.FullName, "RoslynTools.slnx")))
                return directory.FullName;

        throw new InvalidOperationException("Could not locate RoslynTools.slnx.");
    }

    private sealed class WorkingDirectoryPort
        : CommandApplicationPort<EchoRequest, EchoResponse>
    {
        public string? ObservedWorkingDirectory { get; private set; }

        public override ApplicationCommandDefinition Definition { get; } = CreateDefinition("working-directory");

        public override Task<Result<EchoResponse, RtError>> ExecuteAsync(
            EchoRequest request,
            CancellationToken cancellationToken = default)
        {
            ObservedWorkingDirectory = Directory.GetCurrentDirectory();
            return Task.FromResult(Result<EchoResponse, RtError>.Ok(
                new EchoResponse(ObservedWorkingDirectory)));
        }
    }

    private sealed class IoFailurePort(Exception? failure = null)
        : CommandApplicationPort<EchoRequest, EchoResponse>
    {
        public override ApplicationCommandDefinition Definition { get; } = CreateDefinition("io-failure");

        public override Task<Result<EchoResponse, RtError>> ExecuteAsync(
            EchoRequest request,
            CancellationToken cancellationToken = default)
        {
            throw failure ?? new FileNotFoundException("missing solution");
        }
    }

    private sealed class InstallationDoctorPort
        : CommandApplicationPort<DoctorRequest, EchoResponse>
    {
        public int InvocationCount { get; private set; }

        public override ApplicationCommandDefinition Definition { get; } = new(
            DoctorCommandDefinition.Info,
            typeof(DoctorRequest),
            typeof(EchoResponse),
            mcpVisible: true,
            CommandSafety.ReadOnly,
            CommandExecutionPlacement.DaemonPreferred,
            []);

        public override Task<Result<EchoResponse, RtError>> ExecuteAsync(
            DoctorRequest request,
            CancellationToken cancellationToken = default)
        {
            InvocationCount++;
            return Task.FromResult(Result<EchoResponse, RtError>.Ok(new EchoResponse("ok")));
        }
    }

    private sealed class FixedSdkContextGuard(RtError? error) : IDaemonSdkContextGuard
    {
        public string? CheckedDirectory { get; private set; }

        public Result<bool, RtError> Check(string directory)
        {
            CheckedDirectory = directory;
            return error is null
                ? Result<bool, RtError>.Ok(true)
                : Result<bool, RtError>.Err(error);
        }
    }

    private sealed class TemporaryTrustRegistry : IDisposable
    {
        private readonly string _directory;

        public TemporaryTrustRegistry(string name)
        {
            _directory = Path.Combine(
                Path.GetTempPath(),
                $"rt-daemon-{name}-{Guid.NewGuid():N}");
            Registry = new RepositoryTrustRegistry(
                Path.Combine(_directory, "repository-trust.json"));
        }

        public RepositoryTrustRegistry Registry { get; }

        public void Dispose()
        {
            if (Directory.Exists(_directory))
                TestDirectories.DeleteRecursive(_directory);
        }
    }

    private sealed class LegacyEchoPort(string commandName)
        : LegacyCommandApplicationPort<EchoRequest, EchoResponse>
    {
        public override string CommandName => commandName;

        public override Task<EchoResponse> ExecuteAsync(
            EchoRequest request,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new EchoResponse(request.Value.ToUpperInvariant()));
    }

    private static ApplicationCommandDefinition CreateDefinition(
        string commandName,
        CommandExecutionPlacement placement = CommandExecutionPlacement.DaemonPreferred,
        bool mcpVisible = false) => new(
        new RtCommandInfo(
            commandName,
            false,
            true,
            "test",
            "Test command.",
            []),
        typeof(EchoRequest),
        typeof(EchoResponse),
        mcpVisible: mcpVisible,
        CommandSafety.ReadOnly,
        placement,
        commandName.Replace('-', '_') is "outline" or "add_dependency"
            ? [
                new CommandFollowOn("describe", "Inspect the result."),
                new CommandFollowOn("relationships", "Find references.")
            ]
            : []);
}
