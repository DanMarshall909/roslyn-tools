using System.CommandLine;

namespace RoslynTools;

/// <summary>
///     Per-invocation state handed to rt command handlers. System.CommandLine 3 replaced the
///     beta <c>InvocationContext</c> with a plain <see cref="System.CommandLine.ParseResult" /> plus
///     <see cref="CancellationToken" />; this type keeps the handler shape rt commands share
///     (parse result, mutable exit code, cancellation, host services) in one place.
/// </summary>
internal sealed class RtInvocationContext(
    ParseResult parseResult,
    IServiceProvider? services = null,
    CancellationToken cancellationToken = default)
{
    public ParseResult ParseResult { get; } = parseResult;

    public int ExitCode { get; set; }

    /// <summary>Host services supplied by <see cref="App.RunAsync" />; null when a command is invoked directly.</summary>
    public IServiceProvider? Services { get; } = services;

    public CancellationToken GetCancellationToken() => cancellationToken;
}

/// <summary>Cross-cutting behaviour wrapped around every rt command handler.</summary>
internal delegate Task RtInvocationMiddleware(RtInvocationContext context, Func<RtInvocationContext, Task> next);

/// <summary>
///     Ambient host pipeline for rt command handlers. <see cref="App" /> installs the services and
///     middleware for the duration of one CLI invocation; commands invoked without a host (focused
///     tests) run their handler directly.
/// </summary>
internal static class RtInvocationPipeline
{
    private static readonly AsyncLocal<Scope?> CurrentScope = new();

    internal static IDisposable Use(IServiceProvider services, RtInvocationMiddleware? middleware)
    {
        var previous = CurrentScope.Value;
        CurrentScope.Value = new Scope(services, middleware);
        return new Restore(previous);
    }

    internal static async Task<int> InvokeAsync(
        ParseResult parseResult,
        Func<RtInvocationContext, Task> handler,
        CancellationToken cancellationToken)
    {
        var scope = CurrentScope.Value;
        var context = new RtInvocationContext(parseResult, scope?.Services, cancellationToken);
        if (scope?.Middleware is { } middleware)
            await middleware(context, handler);
        else
            await handler(context);
        return context.ExitCode;
    }

    private sealed record Scope(IServiceProvider Services, RtInvocationMiddleware? Middleware);

    private sealed class Restore(Scope? previous) : IDisposable
    {
        public void Dispose() => CurrentScope.Value = previous;
    }
}

/// <summary>Handler registration in the rt shape on top of <see cref="Command.SetAction(Func{ParseResult, CancellationToken, Task{int}})" />.</summary>
internal static class RtCommandHandlerExtensions
{
    public static void SetHandler(this Command command, Func<RtInvocationContext, Task> handler) =>
        command.SetAction((parseResult, cancellationToken) =>
            RtInvocationPipeline.InvokeAsync(parseResult, handler, cancellationToken));

    public static void SetHandler(this Command command, Action<RtInvocationContext> handler) =>
        command.SetHandler(context =>
        {
            handler(context);
            return Task.CompletedTask;
        });

    public static void SetHandler(this Command command, Func<Task> handler) =>
        command.SetHandler(_ => handler());

    public static void SetHandler(this Command command, Action handler) =>
        command.SetHandler(_ =>
        {
            handler();
            return Task.CompletedTask;
        });

    /// <summary>Parses and invokes <paramref name="command" /> as its own root.</summary>
    public static Task<int> InvokeAsync(this Command command, string[] args) =>
        command.Parse(args).InvokeAsync();
}
