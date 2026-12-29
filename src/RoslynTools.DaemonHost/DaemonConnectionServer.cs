using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Pipes;
using System.Text.Json;
using RoslynTools.Daemon.Rpc;

namespace RoslynTools.Daemon;

/// <summary>
///     Answers every client at once, so a busy daemon never looks like a missing one. The
///     dispatcher still runs their operations one at a time.
/// </summary>
internal sealed class DaemonConnectionServer(
    string pipeName,
    DaemonCommandDispatcher dispatcher,
    TextWriter log,
    TimeSpan? idleTimeout,
    string? build = null) : IDisposable
{
    // A connected client that never sends its request must not hold up a stopping daemon.
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(10);
    private long _lastFinished = Stopwatch.GetTimestamp();
    private readonly ConcurrentDictionary<Task, byte> _connections = new();
    private readonly CancellationTokenSource _stopping = new();

    internal string InstanceId { get; } = Guid.NewGuid().ToString("N");

    /// <summary>Serves until stopped, cancelled or idle, then waits for accepted work.</summary>
    internal async Task RunAsync(Action onListening, CancellationToken cancellationToken)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _stopping.Token);
        var idleLifetime = idleTimeout is { } timeout ? new DaemonIdleLifetime(timeout) : null;
        var listener = DaemonPipes.CreateServer(pipeName);
        try
        {
            onListening();
            while (true)
            {
                bool connected;
                try
                {
                    connected = idleLifetime is null
                        ? await WaitForConnectionAsync(listener, stop.Token)
                        : await idleLifetime.WaitForActivityAsync(
                            token => listener.WaitForConnectionAsync(token), stop.Token);
                }
                catch (IOException)
                {
                    // The client hung up before it was accepted, as a reachability probe does.
                    var abandoned = listener;
                    listener = DaemonPipes.CreateServer(pipeName);
                    await abandoned.DisposeAsync();
                    continue;
                }

                if (!connected)
                {
                    // Work that outlasted the wait is activity too: count idle time from its end.
                    if (!_connections.IsEmpty
                        || Stopwatch.GetElapsedTime(Interlocked.Read(ref _lastFinished)) < idleTimeout)
                    {
                        continue;
                    }

                    await log.WriteLineAsync($"[{DaemonServer.Now()}] daemon idle for {idleTimeout}; stopping");
                    break;
                }

                var accepted = listener;
                // Listen again before answering, so there is always an endpoint to connect to.
                listener = DaemonPipes.CreateServer(pipeName);
                Track(ServeAsync(accepted));
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
        }
        finally
        {
            await listener.DisposeAsync();
            dispatcher.BeginDrain();
            try
            {
                DaemonPipes.StopListening(pipeName);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // Accepted work must still finish.
                await log.WriteLineAsync($"[{DaemonServer.Now()}] could not remove {pipeName}: {exception.Message}");
            }

            await Task.WhenAll(_connections.Keys);
        }
    }

    public void Dispose() => _stopping.Dispose();

    private static async Task<bool> WaitForConnectionAsync(
        NamedPipeServerStream listener,
        CancellationToken cancellationToken)
    {
        await listener.WaitForConnectionAsync(cancellationToken);
        return true;
    }

    private void Track(Task connection)
    {
        _connections.TryAdd(connection, 0);
        _ = connection.ContinueWith(
            finished =>
            {
                Interlocked.Exchange(ref _lastFinished, Stopwatch.GetTimestamp());
                _connections.TryRemove(finished, out _);
            },
            CancellationToken.None,
            TaskContinuationOptions.None,
            TaskScheduler.Default);
    }

    private async Task ServeAsync(NamedPipeServerStream pipe)
    {
        await Task.Yield();
        try
        {
            await using (pipe)
            {
                await HandleAsync(pipe);
            }
        }
        catch (Exception exception) when (exception is IOException or OperationCanceledException)
        {
            // The client left: a reachability probe, a cancelled command or a closed session.
        }
        catch (Exception exception)
        {
            // One broken client must not end the daemon the others are using.
            await log.WriteLineAsync(
                $"[{DaemonServer.Now()}] ERROR {exception.GetType().Name}: {exception.Message}");
        }
    }

    private async Task HandleAsync(NamedPipeServerStream pipe)
    {
        using var reader = new StreamReader(pipe, DaemonEncoding.NoBom, false, 1024, true);
        var writer = new StreamWriter(pipe, DaemonEncoding.NoBom, 1024, true) { AutoFlush = true };

        await writer.WriteLineAsync(JsonSerializer.Serialize(
            new DaemonGreeting(DaemonRpcProtocol.CurrentVersion, InstanceId, build), DaemonRpcJson.Options));
        using var requestDeadline = new CancellationTokenSource(RequestTimeout);
        if (await reader.ReadLineAsync(requestDeadline.Token) is not { } line
            || JsonSerializer.Deserialize<DaemonRpcRequest>(line, DaemonRpcJson.Options) is not { } request)
        {
            return;
        }

        if (request.Method == DaemonRpcProtocol.StopMethod)
        {
            await RespondAsync(writer, new DaemonRpcResponse(DaemonRpcProtocol.CurrentVersion, request.RequestId));
            if (request.CommandName is null or "" || request.CommandName == InstanceId)
            {
                await log.WriteLineAsync($"[{DaemonServer.Now()}] stop requested");
                await _stopping.CancelAsync();
            }

            return;
        }

        using var abandoned = new CancellationTokenSource();
        var givenUp = CancelWhenGivenUpAsync(reader, abandoned);
        var response = await dispatcher.ExecuteAsync(request, abandoned.Token);
        await RespondAsync(writer, response);
        await pipe.DisposeAsync();
        await givenUp;
    }

    // A client sends nothing after its request except a cancellation, and one that leaves closes
    // the pipe. Either way the answer is no longer wanted.
    private static async Task CancelWhenGivenUpAsync(StreamReader reader, CancellationTokenSource abandoned)
    {
        try
        {
            await reader.ReadLineAsync();
        }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException
                                          or OperationCanceledException)
        {
            // A broken pipe and a closed one both mean nobody is waiting for the answer.
        }

        await abandoned.CancelAsync();
    }

    private Task RespondAsync(StreamWriter writer, DaemonRpcResponse response) =>
        writer.WriteLineAsync(JsonSerializer.Serialize(
            response with { InstanceId = InstanceId }, DaemonRpcJson.Options));
}
