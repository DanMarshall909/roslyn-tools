using System.CommandLine;
using RoslynTools.Core;
using RoslynTools.Daemon.Rpc;
using RoslynTools.Services;

namespace RoslynTools.Commands;

/// <summary>
/// Converts a method to be asynchronous
/// </summary>
internal sealed class MakeAsyncCommand : IRtCommand, IRefactorCommand
{
    private readonly DaemonRpcRecoveryCoordinator _daemon;
    private readonly MakeAsyncOperation _operation;

    public MakeAsyncCommand(
        DaemonRpcRecoveryCoordinator daemon,
        MakeAsyncOperation operation)
    {
        _daemon = daemon;
        _operation = operation;
    }

    public static RtCommandInfo Info => MakeAsyncCommandDefinition.Info;

    public Command Build()
    {
        var typeOpt = new Option<string>("--type")
        {
            Description = "Class containing the method",
            Required = true
        };
        var methodOpt = new Option<string>("--method")
        {
            Description = "Method name to make async",
            Required = true
        };
        var noRenameOpt = new Option<bool>("--no-rename")
        {
            Description = "Skip renaming to Async suffix"
        };
        var solutionOpt = CommandOptionFactory.CreateSolutionOption("Path to .sln/.slnx");
        var dryRunOpt = new Option<bool>("--dry-run")
        {
            Description = "Preview without writing (default)",
            DefaultValueFactory = _ => true
        };

        var cmd = new Command("make-async", "Convert a synchronous method to async Task<T> and update direct callers");
        cmd.Aliases.Add("ma");
        cmd.AddAll(typeOpt, methodOpt, noRenameOpt, solutionOpt, dryRunOpt);

        cmd.SetHandler(async context =>
        {
            await DaemonCommandExecutor.ExecuteAsync(
                _daemon,
                _operation,
                new MakeAsyncRequest(
                    context.ParseResult.GetValue(typeOpt)!,
                    context.ParseResult.GetValue(methodOpt)!,
                    context.ParseResult.GetValue(noRenameOpt),
                    context.ParseResult.GetValue(solutionOpt),
                    context.ParseResult.GetValue(dryRunOpt)),
                context);
        });

        return cmd;
    }

}
