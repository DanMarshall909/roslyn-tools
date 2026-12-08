using System.CommandLine;
using RoslynTools.Core;
using RoslynTools.Daemon.Rpc;
using RoslynTools.Services;

namespace RoslynTools.Commands;

/// <summary>
/// Replaces a call with a new implementation or method.
/// </summary>
internal sealed class ReplaceCallCommand : IRtCommand, IRefactorCommand
{
    private readonly DaemonRpcRecoveryCoordinator _daemon;
    private readonly ReplaceCallOperation _operation;

    public ReplaceCallCommand(
        DaemonRpcRecoveryCoordinator daemon,
        ReplaceCallOperation operation)
    {
        _daemon = daemon;
        _operation = operation;
    }

    public static RtCommandInfo Info => ReplaceCallCommandDefinition.Info;

    public Command Build()
    {
        var fromOpt = new Option<string>("--from")
        {
            Description = "Full method reference to replace, e.g. Logger.Log",
            Required = true
        };
        var toOpt = new Option<string>("--to")
        {
            Description = "New method name, e.g. LogInfo",
            Required = true
        };
        var solutionOpt = CommandOptionFactory.CreateSolutionOption("Path to the .sln file");
        var dryRunOpt = new Option<bool>("--dry-run")
        {
            Description = "Preview changes without writing to disk (default)",
            DefaultValueFactory = _ => true
        };
        var ifArgIndexOpt = new Option<int?>("--if-arg")
        {
            Description = "Filter: only replace calls where argument at this index matches --if-arg-literal"
        };
        var ifArgLiteralOpt = new Option<string?>("--if-arg-literal")
        {
            Description = "Filter: match this string literal value"
        };

        var cmd = new Command("replace-call", "Replace all invocations of one static method with another")
        {
            fromOpt, toOpt, solutionOpt, dryRunOpt, ifArgIndexOpt, ifArgLiteralOpt
        };
        cmd.Aliases.Add("rc");

        cmd.SetHandler(async context =>
            {
                var from = context.ParseResult.GetValue(fromOpt)!;
                var to = context.ParseResult.GetValue(toOpt)!;
                var solution = context.ParseResult.GetValue(solutionOpt);
                var dryRun = context.ParseResult.GetValue(dryRunOpt);
                var ifArgIndex = context.ParseResult.GetValue(ifArgIndexOpt);
                var ifArgLiteral = context.ParseResult.GetValue(ifArgLiteralOpt);
                await DaemonCommandExecutor.ExecuteAsync(
                    _daemon,
                    _operation,
                    new ReplaceCallRequest(from, to, solution, dryRun, ifArgIndex, ifArgLiteral),
                    context);
            });

        return cmd;
    }

}
