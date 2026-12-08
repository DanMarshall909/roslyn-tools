using System.CommandLine;
using RoslynTools.Cli;
using RoslynTools.Core;
using RoslynTools.Core.Output;
using RoslynTools.Daemon.Rpc;
using RoslynTools.Services;

namespace RoslynTools.Commands;

internal sealed class RelationshipsCommand(
    DaemonRpcRecoveryCoordinator daemon,
    RelationshipsOperation operation)
    : IRtCommand, IInspectCommand, IStructuredOutputCommand
{
    private readonly DaemonRpcRecoveryCoordinator _daemon = daemon;
    private readonly RelationshipsOperation _operation = operation;

    public static RtCommandInfo Info => RelationshipsCommandDefinition.Info;

    public Command Build()
    {
        var mode = new Argument<RelationshipMode>("mode")
        {
            Description = "References, callers, or implementations"
        };
        var symbol = new Argument<string>("symbol")
        {
            Description = "Stable symbol identity, FQN, signature, or unambiguous name"
        };
        var solution = new Option<string?>("--solution")
        {
            Description = "Path to .sln or .slnx"
        };
        var kind = new Option<string?>("--kind")
        {
            Description = "Optional symbol kind filter"
        };
        var includeTests = new Option<bool>("--include-tests")
        {
            Description = "Include callers from test projects"
        };
        var limit = new Option<int>("--limit")
        {
            Description = "Maximum relationship items (1-100)",
            DefaultValueFactory = _ => 100
        };
        var command = new Command("relationships", "Inspect bounded semantic relationships")
        {
            mode,
            symbol,
            solution,
            kind,
            includeTests,
            limit
        };

        command.SetHandler(async context =>
        {
            var request = new RelationshipsRequest(
                context.ParseResult.GetValue(symbol)!,
                context.ParseResult.GetValue(mode),
                context.ParseResult.GetValue(solution),
                context.ParseResult.GetValue(kind),
                context.ParseResult.GetValue(includeTests),
                context.ParseResult.GetValue(limit));
            var result = await DaemonCommandExecutor.ExecuteTypedAsync(
                _daemon,
                _operation,
                request,
                context.GetCancellationToken());
            result.Match(
                value => RtResultRenderer.Write(RtResult<RtResultEnvelope<RelationshipsResult>>.Ok(value)),
                error => RtErrorPresenter.Surface(context, error));
        });
        return command;
    }
}
