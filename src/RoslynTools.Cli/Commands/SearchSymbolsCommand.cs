using System.CommandLine;
using RoslynTools.Cli;
using RoslynTools.Core;
using RoslynTools.Core.Output;
using RoslynTools.Daemon.Rpc;
using RoslynTools.Services;

namespace RoslynTools.Commands;

internal sealed class SearchSymbolsCommand(
    DaemonRpcRecoveryCoordinator daemon,
    SearchSymbolsOperation operation)
    : IRtCommand, IInspectCommand, IStructuredOutputCommand
{
    private readonly DaemonRpcRecoveryCoordinator _daemon = daemon;
    private readonly SearchSymbolsOperation _operation = operation;

    public static RtCommandInfo Info => SearchSymbolsCommandDefinition.Info;

    public Command Build()
    {
        var query = new Argument<string>("query")
        {
            Description = "Exact or partial symbol name, FQN, or signature text"
        };
        var solution = new Option<string?>("--solution")
        {
            Description = "Path to .sln or .slnx"
        };
        var kind = new Option<string?>("--kind")
        {
            Description = "Symbol kind, for example NamedType, Method, Property, Field, or Event"
        };
        var project = new Option<string?>("--project")
        {
            Description = "Exact project name"
        };
        var @namespace = new Option<string?>("--namespace")
        {
            Description = "Exact namespace"
        };
        var accessibility = new Option<string?>("--accessibility")
        {
            Description = "Declared accessibility"
        };
        var genericArity = new Option<int?>("--generic-arity")
        {
            Description = "Exact generic arity"
        };
        var signature = new Option<string?>("--signature")
        {
            Description = "Required signature substring"
        };
        var limit = new Option<int>("--limit")
        {
            Description = "Maximum candidates (1-100)",
            DefaultValueFactory = _ => 50
        };
        var fuzzy = new Option<bool>("--fuzzy")
        {
            Description = "Enable explicit subsequence matching after exact and partial matches"
        };
        var command = new Command("search-symbols", "Find and rank typed symbol candidates")
        {
            query,
            solution,
            kind,
            project,
            @namespace,
            accessibility,
            genericArity,
            signature,
            limit,
            fuzzy
        };

        command.SetHandler(async context =>
        {
            var request = new SearchSymbolsRequest(
                context.ParseResult.GetValue(query)!,
                context.ParseResult.GetValue(solution),
                context.ParseResult.GetValue(kind),
                context.ParseResult.GetValue(project),
                context.ParseResult.GetValue(@namespace),
                context.ParseResult.GetValue(accessibility),
                context.ParseResult.GetValue(genericArity),
                context.ParseResult.GetValue(signature),
                context.ParseResult.GetValue(limit),
                context.ParseResult.GetValue(fuzzy));
            var result = await DaemonCommandExecutor.ExecuteTypedAsync(
                _daemon,
                _operation,
                request,
                context.GetCancellationToken());
            result.Match(
                value => RtResultRenderer.Write(RtResult<RtResultEnvelope<SearchSymbolsResult>>.Ok(value)),
                error => RtErrorPresenter.Surface(context, error));
        });

        return command;
    }
}
