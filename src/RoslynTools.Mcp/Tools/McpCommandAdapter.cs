using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using RoslynTools.Core;
using RoslynTools.Core.CommandDescriptors;
using RoslynTools.Core.Output;
using RoslynTools.Daemon.Rpc;
using RoslynTools.Services;
using RoslynTools.Services.SemanticDiff;

namespace RoslynTools.Mcp.Tools;

/// <summary>
///     Generic MCP adapter for descriptor-backed commands. Descriptors bind JSON directly
///     to their application port's typed request.
/// </summary>
internal sealed class McpCommandAdapter(
    ApplicationCommandCatalog descriptors,
    DaemonRpcRecoveryCoordinator daemonRpc,
    McpHostOptions? hostOptions = null,
    IMcpMsBuildBinding? msBuildBinding = null)
{
    // The output limit a command gets when its product metadata names none; ToolSchemaBuilder
    // advertises the same value as rt/maximumOutputBytes.
    private const int DefaultMaximumOutputBytes = 1_048_576;

    private static readonly JsonSerializerOptions RequestOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly ApplicationCommandCatalog _descriptors = descriptors;
    private readonly DaemonRpcRecoveryCoordinator _daemonRpc = daemonRpc;
    private readonly McpHostOptions _hostOptions = hostOptions ?? new McpHostOptions();
    private readonly IMcpMsBuildBinding _msBuildBinding = msBuildBinding ?? new McpMsBuildBinding();

    public async Task<ToolResult> InvokeAsync(
        string toolName,
        JsonElement arguments,
        CancellationToken cancellationToken = default)
    {
        if (!_descriptors.TryGetByToolName(toolName, out var descriptor)
            || !McpToolAvailability.IsAvailable(descriptor, _hostOptions))
            return new ToolResult(true, $"Unknown tool: {toolName}");

        if (arguments.ValueKind != JsonValueKind.Object)
            return new ToolResult(true, SerializeError(new RtError(
                RtErrorKind.InvalidInput, "Tool arguments must be a JSON object.")));

        var safeArguments = ApplySafetyPolicy(descriptor, arguments);
        if (descriptor.Definition is { RequestVariants.Count: > 0 } definition
            && ValidateRequestVariant(definition, safeArguments) is { } variantError)
            return new ToolResult(true, SerializeError(variantError));

        // Refuse direct file reads here so they are never forwarded to the daemon.
        if (descriptor.Port?.RequestType == typeof(SemanticDiffOperationRequest)
            && safeArguments.EnumerateObject().Any(static property =>
                string.Equals(property.Name, "files", StringComparison.OrdinalIgnoreCase)
                && property.Value.ValueKind == JsonValueKind.Array
                && property.Value.GetArrayLength() > 0))
            return UnsupportedSemanticDiffFiles();

        using var trustScope = _hostOptions.EnterTrustScope();

        // Only the daemon may hold a loaded workspace while it is enabled, so this host never runs
        // such a command itself, not even when the daemon cannot be reached.
        var runsInDaemon = !DaemonRuntime.IsDisabled && BelongsToDaemon(descriptor);

        try
        {
            var port = descriptor.Port
                ?? throw new InvalidOperationException(
                    $"MCP tool '{toolName}' has no application port.");
            var request = JsonSerializer.Deserialize(
                safeArguments.GetRawText(),
                port.RequestType,
                RequestOptions);
            if (request is null)
            {
                return new ToolResult(
                    true,
                    SerializeError(new RtError(
                        RtErrorKind.InvalidInput,
                        $"Invalid input for tool '{toolName}'.")));
            }

            if (request is SemanticDiffOperationRequest semanticDiff)
            {
                if (semanticDiff.Files is { Length: > 0 })
                    return UnsupportedSemanticDiffFiles();

                var gitAdmission = AdmitSemanticDiffGitRequest(semanticDiff);
                if (gitAdmission.IsErr)
                    return new ToolResult(true, SerializeError(gitAdmission.Match(
                        _ => throw new InvalidOperationException("Expected Git admission failure."),
                        error => error)));

                request = gitAdmission.Unwrap();
            }
            else if (request is not DoctorRequest { InstallationOnly: true })
            {
                var admission = AdmitWorkspaceRequest(
                    descriptor,
                    safeArguments,
                    request,
                    registerMsBuild: !runsInDaemon);
                if (admission is not null)
                    return admission;
            }

            // An installation check must still answer when the daemon is what is broken.
            if (runsInDaemon && request is not DoctorRequest { InstallationOnly: true })
            {
                return await InvokeDaemonAsync(
                    descriptor,
                    port,
                    DaemonArguments(request, safeArguments),
                    cancellationToken);
            }

            var result = await port.InvokeAsync(request, cancellationToken);
            if (result.IsError)
                return new ToolResult(
                    true,
                    result.LegacyErrorPayload
                    ?? (result.Error is null
                        ? "Command failed."
                        : SerializeError(result.Error)));

            return ToolResult.Structured(SerializeSuccess(
                ForThisHost(result.Value),
                MaximumOutputBytes(descriptor)));
        }
        catch (RepositoryTrustRequiredException ex)
        {
            return new ToolResult(
                true,
                SerializeError(new RtError(
                    RtErrorKind.TrustRequired,
                    ex.Message,
                    new Dictionary<string, string>
                    {
                        ["solution"] = ex.SolutionPath,
                        ["grantThrough"] = "rt trust add, trusted CLI invocation, or MCP host startup"
                    })));
        }
        catch (Exception ex) when (ex is ArgumentException or JsonException)
        {
            return new ToolResult(
                true,
                SerializeError(new RtError(RtErrorKind.InvalidInput, ex.Message)));
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException)
        {
            return new ToolResult(true, ex.Message);
        }
    }

    /// <summary>Whether this host lists the tool and accepts calls to it.</summary>
    internal bool Offers(string toolName) =>
        _descriptors.TryGetByToolName(toolName, out var descriptor)
        && McpToolAvailability.IsAvailable(descriptor, _hostOptions);

    // The primer is shared with the CLI, which cannot know what this host offers. Policy or
    // missing trust can hide a tool the primer names, and calling it would fail as unknown.
    private object? ForThisHost(object? value) => value is PrimeResult primer
        ? primer with { McpTools = [.. primer.McpTools.Where(Offers)] }
        : value;

    private static bool BelongsToDaemon(ApplicationCommandDescriptor descriptor) =>
        descriptor.Port is not null
        && (RequiresWorkspace(descriptor)
            || descriptor.Definition?.ExecutionPlacement == CommandExecutionPlacement.DaemonPreferred
            || descriptor.Definition is null && DaemonOwnedCommands.Contains(descriptor.ToolName));

    private async Task<ToolResult> InvokeDaemonAsync(
        ApplicationCommandDescriptor descriptor,
        ICommandApplicationPort port,
        JsonElement arguments,
        CancellationToken cancellationToken)
    {
        var recovery = descriptor.Definition is not null
            ? await _daemonRpc.ExecuteAsync(
                descriptor.Definition,
                arguments,
                cancellationToken)
            : await _daemonRpc.ExecuteLegacyAsync(
                descriptor.ToolName,
                arguments,
                ResolveSafety(descriptor),
                cancellationToken);
        if (recovery.Response is not null)
        {
            return ToToolResult(
                recovery.Response,
                port.ResponseType,
                MaximumOutputBytes(descriptor));
        }

        if (!recovery.ShouldFallback)
        {
            return new ToolResult(
                true,
                DaemonRpcRecoveryResult.LostResponseMessage(
                    descriptor.Definition?.Safety ?? ResolveSafety(descriptor)));
        }

        return new ToolResult(true, SerializeError(RtError.ExternalToolFailure(
            $"{recovery.UnavailableReason ?? "The shared rt daemon could not be started."} "
            + "Nothing ran, so the request is safe to retry.",
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["tool"] = descriptor.ToolName,
                ["diagnoseWith"] = "rt maintainer daemon logs"
            })));
    }

    // The daemon must act on the same path this host has just checked, not resolve a relative or
    // missing one again from its own rules.
    private static JsonElement DaemonArguments(object request, JsonElement arguments) => request switch
    {
        SemanticDiffOperationRequest semanticDiff =>
            JsonSerializer.SerializeToElement(semanticDiff, RequestOptions),
        DoctorRequest { InstallationOnly: false } doctor
            when !string.IsNullOrWhiteSpace(doctor.Solution)
                 && Path.IsPathFullyQualified(doctor.Directory) =>
            JsonSerializer.SerializeToElement(
                doctor with { Solution = Path.GetFullPath(doctor.Solution, doctor.Directory) },
                RequestOptions),
        _ => arguments
    };

    private static ToolResult UnsupportedSemanticDiffFiles() =>
        new(true, SerializeError(new RtError(
            RtErrorKind.Unsupported,
            "MCP semantic_diff file mode is unavailable until a contained file reader is implemented. "
            + "Use the local CLI for two-file comparison, or use Git mode with a trusted repository.")));

    private static Result<SemanticDiffOperationRequest, RtError> AdmitSemanticDiffGitRequest(
        SemanticDiffOperationRequest request)
    {
        var directory = request.Directory ?? Environment.CurrentDirectory;
        if (!Path.IsPathFullyQualified(directory))
            return Result<SemanticDiffOperationRequest, RtError>.Err(new RtError(
                RtErrorKind.InvalidInput,
                "MCP semantic_diff Git mode requires an absolute directory."));

        var fullDirectory = Path.GetFullPath(directory);
        if (!RepositoryTrustContext.IsExplicitlyTrustedFor(fullDirectory))
            return Result<SemanticDiffOperationRequest, RtError>.Err(new RtError(
                RtErrorKind.TrustRequired,
                $"Repository evaluation is not trusted for '{fullDirectory}'.",
                new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["directory"] = fullDirectory,
                    ["grantThrough"] = "rt trust add, trusted CLI invocation, or MCP host startup"
                }));

        return Result<SemanticDiffOperationRequest, RtError>.Ok(request with
        {
            Directory = fullDirectory
        });
    }

    private static RtError? ValidateRequestVariant(
        ApplicationCommandDefinition definition,
        JsonElement arguments)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var property in arguments.EnumerateObject())
            if (!names.Add(property.Name))
                return new RtError(RtErrorKind.InvalidInput,
                    $"Duplicate tool argument '{property.Name}'.");

        foreach (var variant in definition.RequestVariants)
        {
            var discriminatorName = WirePropertyName(definition.RequestType, variant.DiscriminatorProperty);
            var hasDiscriminator = TryGetRequestProperty(arguments, discriminatorName, out var discriminator);
            if (hasDiscriminator
                ? discriminator.ValueKind != JsonValueKind.String
                  || !string.Equals(discriminator.GetString(), variant.DiscriminatorValue,
                      StringComparison.OrdinalIgnoreCase)
                : variant.DiscriminatorRequired)
                continue;

            foreach (var property in variant.RequiredProperties)
            {
                var name = WirePropertyName(definition.RequestType, property);
                if (!TryGetRequestProperty(arguments, name, out _))
                    return new RtError(RtErrorKind.InvalidInput,
                        $"Operation '{variant.DiscriminatorValue}' requires '{name}'.");
            }

            foreach (var property in variant.ForbiddenProperties)
            {
                var name = WirePropertyName(definition.RequestType, property);
                if (TryGetRequestProperty(arguments, name, out _))
                    return new RtError(RtErrorKind.InvalidInput,
                        $"Operation '{variant.DiscriminatorValue}' does not allow '{name}'.");
            }

            return null;
        }

        var expected = string.Join(", ", definition.RequestVariants
            .Select(variant => variant.DiscriminatorValue));
        return new RtError(RtErrorKind.InvalidInput,
            $"Invalid operation. Expected one of: {expected}.");
    }

    private static bool TryGetRequestProperty(
        JsonElement arguments,
        string name,
        out JsonElement value)
    {
        foreach (var property in arguments.EnumerateObject())
        {
            if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                value = property.Value;
                return true;
            }
        }

        value = default;
        return false;
    }

    private static string WirePropertyName(Type requestType, string propertyName)
    {
        var property = requestType.GetProperty(propertyName, BindingFlags.Instance | BindingFlags.Public)
            ?? throw new InvalidOperationException(
                $"Request variant property '{propertyName}' does not exist on '{requestType.Name}'.");
        return property.GetCustomAttribute<JsonPropertyNameAttribute>()?.Name
               ?? JsonNamingPolicy.CamelCase.ConvertName(property.Name);
    }

    private ToolResult? AdmitWorkspaceRequest(
        ApplicationCommandDescriptor descriptor,
        JsonElement arguments,
        object? request,
        bool registerMsBuild)
    {
        if (!RequiresWorkspace(descriptor))
            return null;

        var trustRegistry = _hostOptions.TrustRegistry;
        if (trustRegistry is null
            || _hostOptions.TrustedRepositoryRoot is not null)
        {
            if (!registerMsBuild)
            {
                return null;
            }

            try
            {
                MsBuildBootstrap.Register(
                    _hostOptions.TrustedRepositoryRoot ?? Environment.CurrentDirectory);
                return null;
            }
            catch (InvalidOperationException exception)
            {
                return new ToolResult(true, exception.Message);
            }
        }

        var target = ResolveWorkspaceTarget(arguments, request);
        if (target.IsErr)
            return new ToolResult(true, SerializeError(target.Match(
                _ => throw new InvalidOperationException("Expected workspace target resolution failure."),
                error => error)));

        var context = target.Match(
            value => value,
            _ => throw new InvalidOperationException("Expected a resolved workspace target."));
        if (!trustRegistry.IsTrustedFor(context.TrustPath))
        {
            return new ToolResult(true, SerializeError(new RtError(
                RtErrorKind.TrustRequired,
                $"Repository evaluation is not trusted for '{context.TrustPath}'.",
                new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    [context.TargetArgument] = context.TrustPath,
                    ["grantThrough"] = "rt trust add, trusted CLI invocation, or MCP host startup"
                })));
        }

        if (!registerMsBuild)
        {
            return null;
        }

        var binding = _msBuildBinding.EnsureRegistered(context.Directory);
        if (binding.IsErr)
        {
            return new ToolResult(true, SerializeError(binding.Match(
                _ => throw new InvalidOperationException("Expected MSBuild binding failure."),
                error => error)));
        }

        return binding.Unwrap()
            ? null
            : new ToolResult(true, SerializeError(RtError.ExternalToolFailure(
                "The MCP host did not confirm process-global MSBuild registration.",
                new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["mcpRestartRequired"] = "true",
                    ["requestedDirectory"] = context.Directory
                })));
    }

    internal static Result<WorkspaceTarget, RtError> ResolveWorkspaceTarget(
        JsonElement arguments,
        object? request)
    {
        try
        {
            if (request is DoctorRequest doctor)
            {
                if (!Path.IsPathFullyQualified(doctor.Directory))
                    return InvalidWorkspaceTarget();

                var fullDirectory = Path.GetFullPath(doctor.Directory);
                if (string.IsNullOrWhiteSpace(doctor.Solution))
                {
                    return Result<WorkspaceTarget, RtError>.Ok(new WorkspaceTarget(
                        fullDirectory,
                        fullDirectory));
                }

                var fullSolution = Path.GetFullPath(Path.Combine(fullDirectory, doctor.Solution));
                return Result<WorkspaceTarget, RtError>.Ok(new WorkspaceTarget(
                    fullSolution,
                    DirectoryForSolution(fullSolution)));
            }

            if (request is SemanticDiffOperationRequest { Files: null or [], Directory: { } directory })
            {
                if (!Path.IsPathFullyQualified(directory))
                    return InvalidWorkspaceTarget();

                var fullDirectory = Path.GetFullPath(directory);
                return Result<WorkspaceTarget, RtError>.Ok(new WorkspaceTarget(
                    fullDirectory,
                    fullDirectory,
                    "directory"));
            }

            var requestedTarget = TryGetSolution(arguments);
            if (string.IsNullOrWhiteSpace(requestedTarget)
                || !Path.IsPathFullyQualified(requestedTarget))
                return InvalidWorkspaceTarget();

            var fullRequestedTarget = Path.GetFullPath(requestedTarget);
            return Result<WorkspaceTarget, RtError>.Ok(new WorkspaceTarget(
                fullRequestedTarget,
                DirectoryForSolution(fullRequestedTarget)));
        }
        catch (Exception exception) when (exception is ArgumentException
                                          or IOException
                                          or NotSupportedException)
        {
            return Result<WorkspaceTarget, RtError>.Err(new RtError(
                RtErrorKind.InvalidInput,
                $"The requested solution or workspace path is invalid: {exception.Message}"));
        }
    }

    private static Result<WorkspaceTarget, RtError> InvalidWorkspaceTarget() =>
        Result<WorkspaceTarget, RtError>.Err(new RtError(
            RtErrorKind.InvalidInput,
            "Persistent MCP execution requires an absolute solution or workspace directory."));

    private static string? TryGetSolution(JsonElement arguments)
    {
        if (arguments.ValueKind != JsonValueKind.Object)
            return null;

        foreach (var property in arguments.EnumerateObject())
        {
            if (string.Equals(property.Name, "solution", StringComparison.OrdinalIgnoreCase)
                && property.Value.ValueKind == JsonValueKind.String)
                return property.Value.GetString();
        }

        return null;
    }

    private static string DirectoryForSolution(string path) =>
        Path.GetDirectoryName(path)
        ?? throw new ArgumentException("The requested solution has no parent directory.", nameof(path));

    private static bool RequiresWorkspace(ApplicationCommandDescriptor descriptor) =>
        descriptor.Effects.HasFlag(CommandEffects.RepositoryRead)
        || descriptor.Effects.HasFlag(CommandEffects.RepositoryWrite)
        || descriptor.Effects.HasFlag(CommandEffects.RepositoryCodeExecution);

    internal sealed record WorkspaceTarget(
        string TrustPath,
        string Directory,
        string TargetArgument = "solution");

    private static ToolResult ToToolResult(
        DaemonRpcResponse response,
        Type responseType,
        int maximumOutputBytes)
    {
        if (response.Error is not null)
            return new ToolResult(
                true,
                response.Error.LegacyErrorPayload
                ?? (response.Error.Kind is null
                    ? response.Error.Message
                    : SerializeError(new RtError(
                        response.Error.Kind.Value,
                        response.Error.Message,
                        response.Error.Context))));

        if (response.Result is not { } envelope
            || envelope.ValueKind != JsonValueKind.Object
            || !envelope.TryGetProperty("data", out var data))
            return new ToolResult(true, "The daemon returned an invalid command response.");

        try
        {
            var value = data.Deserialize(responseType, DaemonRpcJson.Options);
            return ToolResult.Structured(SerializeSuccess(value, maximumOutputBytes));
        }
        catch (Exception ex) when (ex is JsonException
                                   or InvalidOperationException
                                   or NotSupportedException)
        {
            return new ToolResult(
                true,
                $"The daemon returned an invalid command result: {ex.Message}");
        }
    }

    private static JsonSerializerOptions CreateResponseOptions()
    {
        return new JsonSerializerOptions(JsonEncoders.Select(RtContext.RelaxJson))
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase
        };
    }

    private static int MaximumOutputBytes(ApplicationCommandDescriptor descriptor) =>
        descriptor.Definition?.Product.Limits.MaximumOutputBytes ?? DefaultMaximumOutputBytes;

    private static string SerializeSuccess(object? value, int maximumOutputBytes)
    {
        return value switch
        {
            SemanticDiffOperationResult semanticDiff =>
                SemanticDiffJson.Serialize(semanticDiff.Deltas),
            DescribeResult describe => SerializeDescribe(describe),
            MutationExecutionResult<RenameOperationResult> rename => SerializeRename(rename),
            _ => SerializeWithinLimit(value, maximumOutputBytes)
        };
    }

    // An envelope carries every workspace input and diagnostic. On a large solution that is tens of
    // megabytes, more than an MCP client accepts in one message (Claude Code drops a stdio server
    // after 16 MB). Full evidence is kept while it fits the command's output limit; past that the
    // protocol gets the compact summary the CLI prints, unless full evidence was asked for.
    internal static string SerializeWithinLimit(object? value, int maximumOutputBytes)
    {
        var full = SerializeDefault(value);
        if (value is not ICompactWorkspaceEvidence envelope
            || RtContext.FullWorkspaceEvidence
            || Encoding.UTF8.GetByteCount(full) <= maximumOutputBytes)
        {
            return full;
        }

        return SerializeDefault(envelope.CompactWorkspaceEvidence());
    }

    private static string SerializeDefault(object? value) =>
        JsonSerializer.Serialize(
            value,
            value?.GetType() ?? typeof(object),
            CreateResponseOptions());

    private static string SerializeDescribe(DescribeResult result)
    {
        var serialized = result switch
        {
            { Kind: DescribeResultKind.Compact, Compact: not null } =>
                JsonSerializer.SerializeToNode(result.Compact, CreateResponseOptions()),
            { Kind: DescribeResultKind.Verbose, Verbose: { } verbose } =>
                JsonNode.Parse(verbose.GetRawText()),
            _ => throw new InvalidOperationException(
                "The describe result did not contain its declared value.")
        };
        var payload = serialized?.AsObject()
            ?? throw new InvalidOperationException("The describe result was not a JSON object.");
        if (!string.IsNullOrWhiteSpace(result.SourceRevision))
            payload["sourceRevision"] = result.SourceRevision;
        return payload.ToJsonString(CreateResponseOptions());
    }

    private static string SerializeRename(MutationExecutionResult<RenameOperationResult> execution)
    {
        if (execution.Value is
            {
                Mode: RenameOperationMode.Single,
                Renames.Count: 1
            } single)
        {
            return JsonSerializer.Serialize(single.Renames[0], CreateResponseOptions());
        }

        return JsonSerializer.Serialize(execution, CreateResponseOptions());
    }

    private static string SerializeError(RtError error)
    {
        var options = CreateResponseOptions();
        options.Converters.Add(new JsonStringEnumConverter());
        return JsonSerializer.Serialize(error, options);
    }

    private static CommandSafety ResolveSafety(ApplicationCommandDescriptor descriptor) =>
        descriptor.Definition?.Safety
        ?? DaemonOwnedCommands.All.FirstOrDefault(command =>
            string.Equals(command.Name, descriptor.ToolName, StringComparison.Ordinal))?.Safety
        ?? (descriptor.Safety == CommandSafetyPolicy.DryRunByDefault
            ? CommandSafety.ReviewByDefault
            : CommandSafety.ReadOnly);

    internal static JsonElement ApplySafetyPolicy(
        ApplicationCommandDescriptor descriptor,
        JsonElement arguments)
    {
        if (descriptor.Safety != CommandSafetyPolicy.DryRunByDefault
            || arguments.TryGetProperty("dry-run", out _)
            || arguments.TryGetProperty("dryRun", out _))
            return arguments.Clone();

        var node = JsonNode.Parse(arguments.GetRawText())?.AsObject()
                   ?? new JsonObject();
        node["dry-run"] = true;
        return JsonSerializer.SerializeToElement(node);
    }
}
