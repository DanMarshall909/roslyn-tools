using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using RoslynTools.Configuration;
using RoslynTools.Core;
using RoslynTools.Services;

namespace RoslynTools.Daemon.Rpc;

/// <summary>
///     The daemon's first line on every connection. A client that never receives it has proved
///     that its request was not accepted, however the connection ended.
/// </summary>
/// <param name="Build">
///     The daemon's <see cref="DaemonBuild" />; absent from a daemon older than that check.
/// </param>
internal sealed record DaemonGreeting(int ProtocolVersion, string InstanceId, string? Build = null);

/// <summary>Versioned request for typed command execution owned by the daemon.</summary>
internal sealed record DaemonRpcRequest(
    int ProtocolVersion,
    string RequestId,
    string Method,
    string CommandName,
    JsonElement Arguments,
    string? WorkingDirectory = null,
    string? TrustedRepositoryRoot = null);

/// <summary>Transport-neutral error returned by the daemon RPC boundary.</summary>
internal sealed record DaemonRpcError(
    string Code,
    string Message,
    RtErrorKind? Kind = null,
    IReadOnlyDictionary<string, string>? Context = null,
    string? LegacyErrorPayload = null);

/// <summary>Terminal response for one typed daemon request.</summary>
internal sealed record DaemonRpcResponse(
    int ProtocolVersion,
    string RequestId,
    JsonElement? Result = null,
    DaemonRpcError? Error = null,
    string? InstanceId = null);

internal static class DaemonRpcProtocol
{
    internal const int CurrentVersion = 2;
    internal const string ExecuteCommandMethod = "commands/execute";

    /// <summary>
    ///     Asks the daemon to finish accepted work and exit. The command name carries the
    ///     instance to stop, or is empty to stop whichever daemon answers.
    /// </summary>
    internal const string StopMethod = "daemon/stop";

    /// <summary>
    ///     A second line on a request's own connection. It gives up the request if it has not
    ///     begun, or if it only previews; a mutation that has begun still finishes and answers.
    /// </summary>
    internal const string CancelMethod = "commands/cancel";
}

internal static class DaemonRpcJson
{
    internal static JsonSerializerOptions Options { get; } = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };

    internal static JsonSerializerOptions RequestOptions { get; } = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() }
    };

    internal static JsonElement SerializeExecution(CommandExecutionResult execution) =>
        JsonSerializer.SerializeToElement(execution, Options);
}

internal static class DaemonRpcErrorCodes
{
    internal const string IncompatibleProtocol = "incompatible_protocol";
    internal const string MethodNotFound = "method_not_found";
    internal const string CommandNotFound = "command_not_found";
    internal const string InvalidArguments = "invalid_arguments";
    internal const string CommandFailed = "command_failed";

    /// <summary>The client gave up and the request changed nothing.</summary>
    internal const string Cancelled = "cancelled";

    /// <summary>The daemon is stopping and did not run the request, so it is safe to resend.</summary>
    internal const string Draining = "daemon_draining";
}

/// <summary>Shared daemon transport facts; host adapters own the pipe server lifecycle.</summary>
internal static class DaemonTransport
{
    internal static string PipeName => DaemonStatePaths.PipeName;
}

/// <summary>Process-level daemon routing controls shared by every host adapter.</summary>
internal static class DaemonRuntime
{
    internal const string ExperimentEnvironmentVariable = "RT_DAEMON_EXPERIMENT";
    private static readonly AsyncLocal<bool?> ExperimentOverride = new();

    internal static bool IsDisabled => !IsExperimentEnabled;

    internal static bool IsExperimentEnabled =>
        ExperimentOverride.Value
        ?? Environment.GetEnvironmentVariable(ExperimentEnvironmentVariable) is "1" or "true";

    internal static IDisposable UseExperimentOverride(bool enabled)
    {
        var previous = ExperimentOverride.Value;
        ExperimentOverride.Value = enabled;
        return new DelegateDisposable(() => ExperimentOverride.Value = previous);
    }

    private sealed class DelegateDisposable(Action dispose) : IDisposable
    {
        private Action? _dispose = dispose;

        public void Dispose() => Interlocked.Exchange(ref _dispose, null)?.Invoke();
    }
}

/// <summary>Transport seam for a typed daemon command invocation.</summary>
internal interface IDaemonRpcClient
{
    Task<DaemonRpcAttempt> ExecuteAsync(
        string commandName,
        JsonElement arguments,
        CommandSafety safety,
        CancellationToken cancellationToken = default);
}

/// <summary>What the client can prove about one daemon RPC transport attempt.</summary>
internal enum DaemonRpcAttemptState
{
    Completed,
    UnavailableBeforeDispatch,

    /// <summary>A daemon answered, but it runs a different rt build. Nothing was sent to it.</summary>
    OtherBuild,
    IndeterminateAfterDispatch
}

/// <summary>
///     One structured transport attempt. <see cref="DispatchStarted" /> becomes true before
///     writing begins because a partial/flush failure cannot prove the server received nothing.
/// </summary>
internal sealed record DaemonRpcAttempt
{
    internal DaemonRpcAttempt(
        DaemonRpcAttemptState state,
        DaemonRpcResponse? response,
        bool DispatchStarted)
    {
        if (state == DaemonRpcAttemptState.Completed && (response is null || !DispatchStarted))
            throw new ArgumentException("A completed RPC attempt requires a sent request and response.");
        if (state is DaemonRpcAttemptState.UnavailableBeforeDispatch or DaemonRpcAttemptState.OtherBuild
            && (response is not null || DispatchStarted))
            throw new ArgumentException("An unavailable RPC attempt cannot have dispatched a request.");
        if (state == DaemonRpcAttemptState.IndeterminateAfterDispatch && (response is not null || !DispatchStarted))
            throw new ArgumentException("An indeterminate RPC attempt requires a sent request without a response.");

        State = state;
        Response = response;
        this.DispatchStarted = DispatchStarted;
    }

    public DaemonRpcAttemptState State { get; }
    public DaemonRpcResponse? Response { get; }
    public bool DispatchStarted { get; }

    /// <summary>The daemon to replace when it runs another build.</summary>
    internal string? InstanceId { get; init; }
}

/// <summary>Starts, confirms and stops the shared local daemon.</summary>
internal interface IDaemonLauncher
{
    /// <summary>
    ///     Returns true once a daemon accepts connections, starting one for
    ///     <paramref name="sdkDirectory" /> when none is running.
    /// </summary>
    Task<bool> EnsureStartedAsync(
        string? sdkDirectory = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    ///     Asks a daemon to finish accepted work and exit. A named instance that has already been
    ///     replaced is left alone. Does nothing when no daemon answers.
    /// </summary>
    Task RequestStopAsync(string? instanceId, CancellationToken cancellationToken = default) =>
        Task.CompletedTask;
}

/// <summary>
///     The shared recovery decision consumed by CLI and MCP host adapters.
///     <see cref="ShouldFallback" /> means the request provably never ran, so a host that can
///     take exclusive ownership of the engine may run it itself.
/// </summary>
internal sealed record DaemonRpcRecoveryResult(
    DaemonRpcResponse? Response,
    bool ShouldFallback,
    DaemonRpcAttempt LastAttempt)
{
    /// <summary>Why no daemon could take the request, when that is known.</summary>
    internal string? UnavailableReason { get; init; }

    internal static string LostResponseMessage(CommandSafety safety) =>
        safety.Effect == CommandEffect.ReadOnly
            ? "The daemon stopped before it answered. This command only reads, so it is safe to run again."
            : "The daemon accepted this request but its result is indeterminate; "
              + "inspect the target before retrying.";
}

/// <summary>
///     Gets one request to the one daemon. It starts a missing daemon and replaces one bound to
///     another SDK or protocol, and resends only requests that provably never ran.
/// </summary>
internal sealed class DaemonRpcRecoveryCoordinator
{
    // Another client may stop the daemon between its start and our request, so a start can need
    // repeating; the bound turns a daemon that never becomes usable into an error.
    internal const int MaximumStarts = 10;

    private readonly IDaemonRpcClient _daemonRpc;
    private readonly IDaemonLauncher _daemonLauncher;
    private readonly bool _autoStart;

    internal DaemonRpcRecoveryCoordinator(
        IDaemonRpcClient daemonRpc,
        IDaemonLauncher daemonLauncher)
        : this(daemonRpc, daemonLauncher, autoStart: true)
    {
    }

    public DaemonRpcRecoveryCoordinator(
        IDaemonRpcClient daemonRpc,
        IDaemonLauncher daemonLauncher,
        HostConfigurationResolution configuration)
        : this(daemonRpc, daemonLauncher, configuration.Effective.Daemon.AutoStart)
    {
    }

    internal DaemonRpcRecoveryCoordinator(
        IDaemonRpcClient daemonRpc,
        IDaemonLauncher daemonLauncher,
        bool autoStart)
    {
        _daemonRpc = daemonRpc;
        _daemonLauncher = daemonLauncher;
        _autoStart = autoStart;
    }

    internal async Task<DaemonRpcRecoveryResult> ExecuteAsync(
        ApplicationCommandDefinition definition,
        JsonElement arguments,
        CancellationToken cancellationToken = default) =>
        await ExecuteLegacyAsync(
            definition.Name,
            arguments,
            definition.Safety,
            cancellationToken);

    internal async Task<DaemonRpcRecoveryResult> ExecuteLegacyAsync(
        string commandName,
        JsonElement arguments,
        CommandSafety safety,
        CancellationToken cancellationToken = default)
    {
        for (var starts = 0; ; starts++)
        {
            var attempt = await _daemonRpc.ExecuteAsync(
                commandName,
                arguments,
                safety,
                cancellationToken);
            var sdkDirectory = SdkDirectoryOf(arguments);
            switch (attempt.State)
            {
                case DaemonRpcAttemptState.IndeterminateAfterDispatch:
                    return new DaemonRpcRecoveryResult(null, false, attempt);
                case DaemonRpcAttemptState.Completed when !NeedsAnotherDaemon(attempt.Response!):
                    return new DaemonRpcRecoveryResult(attempt.Response, false, attempt);
            }

            if (!_autoStart || starts == MaximumStarts)
            {
                return attempt.Response is { } refused && refused.Error?.Code != DaemonRpcErrorCodes.Draining
                    ? new DaemonRpcRecoveryResult(refused, false, attempt)
                    : new DaemonRpcRecoveryResult(null, true, attempt)
                    {
                        UnavailableReason = _autoStart ? null : AutoStartOffReason(attempt.State)
                    };
            }

            if (attempt.State == DaemonRpcAttemptState.OtherBuild)
            {
                await _daemonLauncher.RequestStopAsync(attempt.InstanceId, cancellationToken);
            }

            if (attempt.Response is { } unusable)
            {
                if (unusable.Error?.Context?.TryGetValue("requestedDirectory", out var requested) == true)
                {
                    sdkDirectory = requested;
                }

                await _daemonLauncher.RequestStopAsync(unusable.InstanceId, cancellationToken);
            }

            try
            {
                if (!await _daemonLauncher.EnsureStartedAsync(sdkDirectory, cancellationToken))
                {
                    return new DaemonRpcRecoveryResult(null, true, attempt);
                }
            }
            catch (DaemonExecutableMissingException exception)
            {
                return new DaemonRpcRecoveryResult(null, true, attempt) { UnavailableReason = exception.Message };
            }
        }
    }

    private static string AutoStartOffReason(DaemonRpcAttemptState state) =>
        state == DaemonRpcAttemptState.OtherBuild
            ? "The running rt daemon is a different build and daemon.autoStart is off. "
              + "Run `rt maintainer daemon stop`, then `rt maintainer daemon start`."
            : "No rt daemon is running and daemon.autoStart is off. Run `rt maintainer daemon start`.";

    private static bool NeedsAnotherDaemon(DaemonRpcResponse response) =>
        response.Error is { } error
        && (error.Code is DaemonRpcErrorCodes.Draining or DaemonRpcErrorCodes.IncompatibleProtocol
            // Only a proven SDK difference is cured by a new daemon; an SDK that cannot be
            // selected at all fails the same way every time.
            || error.Context?.ContainsKey("requestedMsBuildPath") == true
            && error.Context.ContainsKey("daemonRestartRequired"));

    private static string? SdkDirectoryOf(JsonElement arguments)
    {
        if (arguments.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        return PathArgument(arguments, "solution") is { } solution
            ? Path.GetDirectoryName(solution)
            : PathArgument(arguments, "directory");
    }

    private static string? PathArgument(JsonElement arguments, string name) => arguments
        .EnumerateObject()
        .Where(property => string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase)
                           && property.Value.ValueKind == JsonValueKind.String)
        .Select(property => property.Value.GetString())
        .FirstOrDefault(value => !string.IsNullOrWhiteSpace(value) && Path.IsPathFullyQualified(value));
}

/// <summary>Thin local-RPC client for a typed daemon command invocation.</summary>
internal sealed class DaemonRpcClient : IDaemonRpcClient
{
    private static readonly TimeSpan GreetingTimeout = TimeSpan.FromSeconds(10);
    private readonly string _pipeName;
    private readonly Func<string?> _requiredBuild;

    private static readonly UTF8Encoding NoBom = new(false, true);
    public DaemonRpcClient()
        : this(DaemonTransport.PipeName, DaemonBuild.Installed)
    {
    }

    /// <summary>Talks to the daemon at one pipe.</summary>
    /// <param name="requiredBuild">The only build to accept, or null to accept any.</param>
    internal DaemonRpcClient(string pipeName, Func<string?>? requiredBuild = null)
    {
        _pipeName = pipeName;
        _requiredBuild = requiredBuild ?? (() => null);
    }

    public async Task<DaemonRpcAttempt> ExecuteAsync(
        string commandName,
        JsonElement arguments,
        CommandSafety safety,
        CancellationToken cancellationToken = default)
    {
        var waitForTerminalResponse = safety.Effect == CommandEffect.Mutation;
        var dispatchStarted = false;

        // A cold solution load takes minutes, so an accepted request has no deadline of its own:
        // it ends with a response, a broken pipe, or the caller's cancellation.
        await using var pipe = DaemonPipes.CreateClient(_pipeName);
        var responseToken = waitForTerminalResponse
            ? CancellationToken.None
            : cancellationToken;
        using var closePipeOnCancellation = responseToken.Register(pipe.Dispose);

        try
        {
            // Reading the installed files can be slow, and a connected daemon waits only so long.
            var requiredBuild = _requiredBuild();
            using var connectDeadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            connectDeadline.CancelAfter(TimeSpan.FromSeconds(1));
            await pipe.ConnectAsync(connectDeadline.Token);
            if (waitForTerminalResponse)
                cancellationToken.ThrowIfCancellationRequested();

            var request = new DaemonRpcRequest(
                DaemonRpcProtocol.CurrentVersion,
                Guid.NewGuid().ToString("N"),
                DaemonRpcProtocol.ExecuteCommandMethod,
                commandName,
                arguments.Clone(),
                Directory.GetCurrentDirectory(),
                RepositoryTrustContext.TrustedRepositoryRoot);
            // Never disposed: it holds nothing back, and flushing a pipe the daemon has already
            // closed would throw away the answer.
            var writer = new StreamWriter(pipe, NoBom, 1024, true) { AutoFlush = true };
            using var reader = new StreamReader(pipe, NoBom, false, 1024, true);
            using var greetingDeadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            greetingDeadline.CancelAfter(GreetingTimeout);
            if (await reader.ReadLineAsync(greetingDeadline.Token) is not { } greetingLine)
            {
                return new DaemonRpcAttempt(
                    DaemonRpcAttemptState.UnavailableBeforeDispatch, null, DispatchStarted: false);
            }

            var greeting = JsonSerializer.Deserialize<DaemonGreeting>(greetingLine, DaemonRpcJson.Options);
            if (requiredBuild is not null && greeting?.Build != requiredBuild)
            {
                return new DaemonRpcAttempt(DaemonRpcAttemptState.OtherBuild, null, DispatchStarted: false)
                {
                    InstanceId = greeting?.InstanceId
                };
            }

            dispatchStarted = true;
            await writer.WriteLineAsync(
                JsonSerializer.Serialize(request, DaemonRpcJson.Options).AsMemory(),
                waitForTerminalResponse ? CancellationToken.None : cancellationToken);

            var answer = reader.ReadLineAsync(responseToken).AsTask();
            if (waitForTerminalResponse)
            {
                await GiveUpWhenCancelledAsync(answer, writer, cancellationToken);
            }

            var line = await answer;
            if (line is null)
            {
                responseToken.ThrowIfCancellationRequested();
            }

            var response = line is null
                ? null
                : JsonSerializer.Deserialize<DaemonRpcResponse>(line, DaemonRpcJson.Options);
            if (response?.Error?.Code == DaemonRpcErrorCodes.Cancelled)
            {
                throw new OperationCanceledException(response.Error.Message, cancellationToken);
            }

            return response is null
                ? new DaemonRpcAttempt(
                    DaemonRpcAttemptState.IndeterminateAfterDispatch,
                    null,
                    DispatchStarted: true)
                : new DaemonRpcAttempt(
                    DaemonRpcAttemptState.Completed,
                    response,
                    DispatchStarted: true);
        }
        catch (OperationCanceledException exception) when (
            cancellationToken.IsCancellationRequested
            && (exception.CancellationToken == cancellationToken
                || ShouldPreserveCallerCancellation(dispatchStarted, safety)))
        {
            throw;
        }
        catch (Exception ex) when (ex is IOException
                                   or JsonException
                                   or OperationCanceledException
                                   or ObjectDisposedException
                                   or UnauthorizedAccessException)
        {
            // Cancellation closes the pipe, which can surface as a broken read instead.
            if (ShouldPreserveCallerCancellation(dispatchStarted, safety))
            {
                cancellationToken.ThrowIfCancellationRequested();
            }

            return new DaemonRpcAttempt(
                dispatchStarted
                    ? DaemonRpcAttemptState.IndeterminateAfterDispatch
                    : DaemonRpcAttemptState.UnavailableBeforeDispatch,
                null,
                dispatchStarted);
        }
    }

    // The daemon answers either way: that the request was given up, or what a mutation that had
    // already begun did. So the caller learns the truth instead of guessing.
    private static async Task GiveUpWhenCancelledAsync(
        Task<string?> answer,
        StreamWriter writer,
        CancellationToken cancellationToken)
    {
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var registration = cancellationToken.Register(() => cancelled.TrySetResult());
        if (await Task.WhenAny(answer, cancelled.Task) == answer)
        {
            return;
        }

        try
        {
            await writer.WriteLineAsync(DaemonRpcProtocol.CancelMethod);
        }
        catch (IOException)
        {
            // The answer, or its loss, is already on the way to the caller.
        }
    }

    internal static bool ShouldPreserveCallerCancellation(
        bool dispatchStarted,
        CommandSafety safety) =>
        !dispatchStarted || safety.Effect == CommandEffect.ReadOnly;
}

internal interface IDaemonSdkContextGuard
{
    Result<bool, RtError> Check(string directory);
}

/// <summary>
///     Gives an operation the client's current directory, so relative arguments mean what they
///     meant to the caller. Only a daemon process may register one: it changes process state.
/// </summary>
internal interface IDaemonProcessContext
{
    IDisposable Enter(string? workingDirectory);
}

/// <summary>
/// Resolves typed command application ports and executes them without entering CLI parsing or output rendering.
/// Runs one operation at a time: services share a workspace loader that replaces its workspace on each load.
/// </summary>
internal sealed class DaemonCommandDispatcher : IDisposable
{
    private readonly Dictionary<string, ICommandApplicationPort> _ports;
    private readonly RepositoryTrustRegistry? _trustRegistry;
    private readonly IDaemonSdkContextGuard? _sdkContextGuard;
    private readonly IDaemonProcessContext? _processContext;
    private readonly SemaphoreSlim _operationGate = new(1, 1);
    private readonly CancellationTokenSource _draining = new();

    internal DaemonCommandDispatcher(
        IEnumerable<ICommandApplicationPort> ports,
        RepositoryTrustRegistry? trustRegistry = null,
        IDaemonSdkContextGuard? sdkContextGuard = null,
        IDaemonProcessContext? processContext = null)
    {
        _ports = ports.ToDictionary(port => port.Definition.Name, StringComparer.Ordinal);
        _trustRegistry = trustRegistry;
        _sdkContextGuard = sdkContextGuard;
        _processContext = processContext;
    }

    /// <summary>
    ///     Refuses every operation that has not begun. The running one finishes; the refused ones
    ///     report <see cref="DaemonRpcErrorCodes.Draining" />, so their clients can resend them.
    /// </summary>
    internal void BeginDrain() => _draining.Cancel();

    public void Dispose()
    {
        _draining.Dispose();
        _operationGate.Dispose();
    }

    /// <summary>Runs one request when the requests before it are done.</summary>
    /// <param name="request">The command to run.</param>
    /// <param name="cancellationToken">
    ///     Cancelled when the client no longer wants the answer. A mutation that has begun ignores
    ///     it, because half a change is worse than an unwanted one.
    /// </param>
    internal async Task<DaemonRpcResponse> ExecuteAsync(
        DaemonRpcRequest request,
        CancellationToken cancellationToken = default)
    {
        if (request.ProtocolVersion != DaemonRpcProtocol.CurrentVersion)
            return Failure(request, DaemonRpcErrorCodes.IncompatibleProtocol,
                $"Unsupported daemon RPC protocol {request.ProtocolVersion}; expected {DaemonRpcProtocol.CurrentVersion}.");

        if (!string.Equals(request.Method, DaemonRpcProtocol.ExecuteCommandMethod, StringComparison.Ordinal))
            return Failure(request, DaemonRpcErrorCodes.MethodNotFound, $"Unknown RPC method '{request.Method}'.");

        if (!_ports.TryGetValue(NormalizeCommandName(request.CommandName), out var port))
            return Failure(request, DaemonRpcErrorCodes.CommandNotFound,
                $"Command '{request.CommandName}' does not have a typed application port.");

        if (port.Definition.ExecutionPlacement != CommandExecutionPlacement.DaemonPreferred
            && !port.Definition.McpVisible)
            return Failure(
                request,
                DaemonRpcErrorCodes.CommandNotFound,
                $"Command '{request.CommandName}' is in-process only and unavailable through daemon RPC.");

        object? typedRequest;
        try
        {
            typedRequest = JsonSerializer.Deserialize(
                request.Arguments.GetRawText(),
                port.RequestType,
                DaemonRpcJson.RequestOptions);
        }
        catch (JsonException ex)
        {
            return Failure(request, DaemonRpcErrorCodes.InvalidArguments, ex.Message);
        }

        if (typedRequest is null)
            return Failure(request, DaemonRpcErrorCodes.InvalidArguments, "Command arguments cannot be null.");

        // ADR-0100: only the CLI may compare two arbitrary files. No daemon client may name them.
        if (typedRequest is Services.SemanticDiff.SemanticDiffOperationRequest { Files.Length: > 0 })
        {
            return Failure(
                request,
                DaemonRpcErrorCodes.InvalidArguments,
                "The files comparison is available only through the rt CLI.");
        }

        var requiresWorkspaceAdmission = typedRequest is not DoctorRequest { InstallationOnly: true };
        if (_sdkContextGuard is not null && requiresWorkspaceAdmission)
        {
            DaemonRequestTarget target;
            if (_trustRegistry is not null)
            {
                try
                {
                    target = ResolveRequestTarget(request);
                }
                catch (Exception exception) when (exception is ArgumentException
                                                  or IOException
                                                  or NotSupportedException)
                {
                    return TrustRequired(request, RequestedTargetText(request));
                }

                if (!IsTrustedTarget(request, target))
                {
                    return TrustRequired(request, target.TrustPath);
                }
            }
            else
            {
                try
                {
                    target = ResolveRequestTarget(request);
                }
                catch (Exception exception) when (exception is ArgumentException
                                                  or IOException
                                                  or NotSupportedException)
                {
                    return Failure(request, DaemonRpcErrorCodes.InvalidArguments, exception.Message);
                }
            }

            var compatibility = _sdkContextGuard.Check(target.SdkDirectory);
            if (compatibility.IsErr)
            {
                var error = compatibility.Match(
                    _ => throw new InvalidOperationException("Expected daemon SDK compatibility failure."),
                    value => value);
                return Failure(request, DaemonRpcErrorCodes.CommandFailed, error);
            }
        }

        try
        {
            using var admission = CancellationTokenSource.CreateLinkedTokenSource(
                cancellationToken, _draining.Token);
            await _operationGate.WaitAsync(admission.Token);
        }
        catch (OperationCanceledException)
        {
            return cancellationToken.IsCancellationRequested
                ? Failure(request, DaemonRpcErrorCodes.Cancelled, "The request was cancelled before it began.")
                : Failure(request, DaemonRpcErrorCodes.Draining, "The daemon is stopping.");
        }

        var operationToken = port.Definition.Safety.Effect == CommandEffect.ReadOnly || IsPreview(typedRequest)
            ? cancellationToken
            : CancellationToken.None;
        try
        {
            // A free gate can be taken in the instant the drain begins.
            if (_draining.IsCancellationRequested)
            {
                return Failure(request, DaemonRpcErrorCodes.Draining, "The daemon is stopping.");
            }

            using var processContext = _processContext?.Enter(request.WorkingDirectory);
            using var trustScope = EnterTrustScope(request);
            var result = await port.InvokeAsync(typedRequest, operationToken);

            if (result.IsError)
                return result.Error is null
                    ? Failure(request, DaemonRpcErrorCodes.CommandFailed, "Command failed.")
                    : Failure(
                        request,
                        DaemonRpcErrorCodes.CommandFailed,
                        result.Error,
                        result.LegacyErrorPayload);

            return Success(request, new CommandExecutionResult(result.Value, port.Definition.SuggestedTools));
        }
        catch (OperationCanceledException) when (operationToken.IsCancellationRequested)
        {
            return Failure(
                request, DaemonRpcErrorCodes.Cancelled, "The request was cancelled. It changed nothing.");
        }
        catch (RepositoryTrustRequiredException ex)
        {
            return TrustRequired(request, ex.SolutionPath);
        }
        catch (Exception ex) when (ex is ArgumentException or JsonException)
        {
            return Failure(
                request,
                DaemonRpcErrorCodes.CommandFailed,
                new RtError(RtErrorKind.InvalidInput, ex.Message));
        }
        catch (Exception ex) when (ex is InvalidOperationException
                                   or IOException
                                   or UnauthorizedAccessException)
        {
            return Failure(request, DaemonRpcErrorCodes.CommandFailed, ex.Message);
        }
        catch (Exception ex)
        {
            // Without an answer the client could only report that the result is unknown.
            return Failure(
                request,
                DaemonRpcErrorCodes.CommandFailed,
                $"The command failed unexpectedly. {ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            _operationGate.Release();
        }
    }

    private static DaemonRpcResponse Success(DaemonRpcRequest request, CommandExecutionResult execution)
    {
        try
        {
            return new DaemonRpcResponse(
                DaemonRpcProtocol.CurrentVersion,
                request.RequestId,
                DaemonRpcJson.SerializeExecution(execution));
        }
        catch (Exception exception) when (exception is JsonException
                                              or NotSupportedException
                                              or InvalidOperationException)
        {
            return Failure(
                request,
                DaemonRpcErrorCodes.CommandFailed,
                $"The command ran, but its result could not be returned: {exception.Message}");
        }
    }

    /// <summary>True for a mutation request that asks only to see the change.</summary>
    private static bool IsPreview(object request)
    {
        var type = request.GetType();
        return type.GetProperty("DryRun")?.GetValue(request) is true
               && type.GetProperty("Apply")?.GetValue(request) is not true;
    }

    // The pipe admits only the current user, who could equally record persistent trust, so an
    // invocation's own --trust-repository root is honoured for that one request.
    private IDisposable? EnterTrustScope(DaemonRpcRequest request) =>
        request.TrustedRepositoryRoot is { } root
            ? RepositoryTrustContext.UseExplicitTrust(root)
            : _trustRegistry is null
                ? null
                : RepositoryTrustContext.UsePersistentTrust(
                    _trustRegistry,
                    requireAbsoluteSolutionPath: true);

    private bool IsTrustedTarget(DaemonRpcRequest request, DaemonRequestTarget target)
    {
        if (request.TrustedRepositoryRoot is null)
        {
            return _trustRegistry!.IsTrustedFor(target.TrustPath);
        }

        using var scope = RepositoryTrustContext.UseExplicitTrust(request.TrustedRepositoryRoot);
        return RepositoryTrustContext.IsExplicitlyTrustedFor(target.TrustPath);
    }

    private static DaemonRpcResponse Failure(DaemonRpcRequest request, string code, string message) =>
        new(DaemonRpcProtocol.CurrentVersion, request.RequestId, Error: new DaemonRpcError(code, message));

    private static DaemonRequestTarget ResolveRequestTarget(DaemonRpcRequest request)
    {
        var workingDirectory = request.TrustedRepositoryRoot is { } trustedRoot
            ? Path.GetFullPath(trustedRoot)
            : string.IsNullOrWhiteSpace(request.WorkingDirectory)
                ? null
                : Path.GetFullPath(request.WorkingDirectory);
        if (request.Arguments.ValueKind != JsonValueKind.Object)
            return FromWorkingDirectory(workingDirectory);

        foreach (var property in request.Arguments.EnumerateObject())
        {
            if (!string.Equals(property.Name, "solution", StringComparison.OrdinalIgnoreCase)
                || property.Value.ValueKind != JsonValueKind.String
                || string.IsNullOrWhiteSpace(property.Value.GetString()))
                continue;

            var solution = property.Value.GetString()!;
            if (request.TrustedRepositoryRoot is { } solutionRoot)
            {
                solution = Path.GetFullPath(solution, solutionRoot);
            }

            if (!Path.IsPathFullyQualified(solution))
            {
                throw new ArgumentException(
                    "A persistent multi-repository daemon requires an absolute solution path.");
            }

            var resolved = Path.GetFullPath(solution);
            return new DaemonRequestTarget(
                resolved,
                Path.GetDirectoryName(resolved)
                ?? workingDirectory
                ?? throw new ArgumentException("The solution path has no SDK inspection directory."));
        }

        foreach (var property in request.Arguments.EnumerateObject())
        {
            if (!string.Equals(property.Name, "directory", StringComparison.OrdinalIgnoreCase)
                || property.Value.ValueKind != JsonValueKind.String
                || string.IsNullOrWhiteSpace(property.Value.GetString()))
                continue;

            var directory = property.Value.GetString()!;
            if (!Path.IsPathFullyQualified(directory))
                throw new ArgumentException("A daemon request directory must be absolute.");
            var resolved = Path.GetFullPath(directory);
            return new DaemonRequestTarget(resolved, resolved);
        }

        return FromWorkingDirectory(workingDirectory);
    }

    private static DaemonRequestTarget FromWorkingDirectory(string? workingDirectory)
    {
        if (workingDirectory is null)
        {
            throw new ArgumentException(
                "A daemon request must provide an absolute solution, directory, or working directory.");
        }

        return new DaemonRequestTarget(workingDirectory, workingDirectory);
    }

    private static string RequestedTargetText(DaemonRpcRequest request)
    {
        if (request.Arguments.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in request.Arguments.EnumerateObject())
                if (string.Equals(property.Name, "solution", StringComparison.OrdinalIgnoreCase)
                    && property.Value.ValueKind == JsonValueKind.String
                    && !string.IsNullOrWhiteSpace(property.Value.GetString()))
                    return property.Value.GetString()!;
        }

        return request.WorkingDirectory ?? "<unspecified>";
    }

    private static DaemonRpcResponse TrustRequired(DaemonRpcRequest request, string target)
    {
        var exception = RepositoryTrustRequiredException.ForSolution(target);
        return Failure(
            request,
            DaemonRpcErrorCodes.CommandFailed,
            new RtError(
                RtErrorKind.TrustRequired,
                exception.Message,
                new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["solution"] = target,
                    ["grantThrough"] = "rt trust add or an invocation-scoped trusted CLI command"
                }));
    }

    private sealed record DaemonRequestTarget(string TrustPath, string SdkDirectory);

    private static DaemonRpcResponse Failure(
        DaemonRpcRequest request,
        string code,
        RtError error,
        string? legacyErrorPayload = null) =>
        new(
            DaemonRpcProtocol.CurrentVersion,
            request.RequestId,
            Error: new DaemonRpcError(
                code,
                legacyErrorPayload ?? error.Message,
                error.Kind,
                error.Context,
                legacyErrorPayload));

    private static string NormalizeCommandName(string commandName) =>
        commandName.Replace('-', '_');
}
