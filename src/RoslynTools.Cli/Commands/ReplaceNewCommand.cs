using System.CommandLine;
using RoslynTools.Core;
using RoslynTools.Daemon.Rpc;
using RoslynTools.Services;

namespace RoslynTools.Commands;

/// <summary>
/// Replaces an old call with a new implementation or method.
/// </summary>
internal sealed class ReplaceNewCommand : IRtCommand, IRefactorCommand
{
    private readonly DaemonRpcRecoveryCoordinator _daemon;
    private readonly ReplaceNewOperation _operation;

    public ReplaceNewCommand(
        DaemonRpcRecoveryCoordinator daemon,
        ReplaceNewOperation operation)
    {
        _daemon = daemon;
        _operation = operation;
    }

    public static RtCommandInfo Info => ReplaceNewCommandDefinition.Info;

    public Command Build()
    {
        var typeOpt = new Option<string>("--type")
        {
            Description = "Type name to replace, e.g. Option<string> or Option<string?>",
            Required = true
        };
        var withOpt = new Option<string>("--with")
        {
            Description = "Replacement: method name or factory call",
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
        var dropMatchedArgOpt = new Option<bool>("--drop-matched-arg")
        {
            Description = "Drop the matched --if-arg argument from the replacement call (remaining args are forwarded)"
        };

        var cmd = new Command("replace-new", "Replace all constructor invocations of a type with a method call")
        {
            typeOpt, withOpt, solutionOpt, dryRunOpt, ifArgIndexOpt, ifArgLiteralOpt, dropMatchedArgOpt
        };
        cmd.Aliases.Add("rn");

        cmd.SetHandler(async context =>
        {
            await DaemonCommandExecutor.ExecuteAsync(
                _daemon,
                _operation,
                new ReplaceNewRequest(
                    context.ParseResult.GetValue(typeOpt)!,
                    context.ParseResult.GetValue(withOpt)!,
                    context.ParseResult.GetValue(ifArgIndexOpt),
                    context.ParseResult.GetValue(ifArgLiteralOpt),
                    context.ParseResult.GetValue(dropMatchedArgOpt),
                    context.ParseResult.GetValue(solutionOpt),
                    context.ParseResult.GetValue(dryRunOpt)),
                context);
        });

        return cmd;
    }

}
