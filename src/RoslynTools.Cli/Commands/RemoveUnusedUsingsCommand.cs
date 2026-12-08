using System.CommandLine;
using RoslynTools.Core;
using RoslynTools.Daemon.Rpc;
using RoslynTools.Services;

namespace RoslynTools.Commands;

/// <summary>Removes compiler-confirmed unnecessary C# using directives.</summary>
internal sealed class RemoveUnusedUsingsCommand(
    DaemonRpcRecoveryCoordinator daemon,
    RemoveUnusedUsingsOperation operation) : IRtCommand, IRefactorCommand
{
    private readonly DaemonRpcRecoveryCoordinator _daemon = daemon;
    private readonly RemoveUnusedUsingsOperation _operation = operation;

    public static RtCommandInfo Info => RemoveUnusedUsingsCommandDefinition.Info;

    public Command Build()
    {
        var fileArg = new Argument<string?>("file")
        {
            Description = "Optional .cs file path; omit to process every eligible file in the solution",
            DefaultValueFactory = _ => null
        };
        var solutionOpt = CommandOptionFactory.CreateSolutionOption("Path to .sln/.slnx");
        var dryRunOpt = CommandOptionFactory.CreateDryRunOption();
        var applyOpt = new Option<bool>("--apply")
        {
            Description = "Write the reviewed removals to disk"
        };
        var command = new Command(
            "remove-unused-usings",
            "Remove compiler-confirmed unnecessary C# using directives")
        {
            fileArg,
            solutionOpt,
            dryRunOpt,
            applyOpt
        };
        command.Aliases.Add("remove-unused-imports");
        CommandOptionFactory.RejectConflictingApplyAndDryRun(command, dryRunOpt, applyOpt);

        command.SetHandler(async context =>
        {
            await DaemonCommandExecutor.ExecuteAsync(
                _daemon,
                _operation,
                new RemoveUnusedUsingsRequest(
                    context.ParseResult.GetValue(fileArg),
                    context.ParseResult.GetValue(solutionOpt),
                    DryRun: context.ParseResult.GetValue(dryRunOpt)
                            && !context.ParseResult.GetValue(applyOpt)),
                context);
        });

        return command;
    }
}
