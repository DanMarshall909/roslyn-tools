using System.CommandLine;
using RoslynTools.Core;
using RoslynTools.Daemon.Rpc;
using RoslynTools.Services;

namespace RoslynTools.Commands;

/// <summary>
/// Extracts a class from the solution.
/// </summary>
internal sealed class ExtractClassCommand(
    DaemonRpcRecoveryCoordinator daemon,
    ExtractClassOperation operation) : IRtCommand, IRefactorCommand
{
    private readonly DaemonRpcRecoveryCoordinator _daemon = daemon;
    private readonly ExtractClassOperation _operation = operation;
    public static RtCommandInfo Info => ExtractClassCommandDefinition.Info;

    public Command Build()
    {
        var typeOpt = new Option<string>("--type")
        {
            Description = "Source class name",
            Required = true
        };
        var membersOpt = new Option<string>("--members")
        {
            Description = "Comma-separated member names to extract",
            Required = true
        };
        var newTypeOpt = new Option<string>("--new-type")
        {
            Description = "Name for the new class",
            Required = true
        };
        var staticOpt = new Option<bool>("--static")
        {
            Description = "Make the new class static (no injection)"
        };
        var solutionOpt = CommandOptionFactory.CreateSolutionOption("Path to .sln/.slnx");
        var outputDirOpt = new Option<string?>("--output-dir")
        {
            Description = "Directory for new file"
        };
        var dryRunOpt = new Option<bool>("--dry-run")
        {
            Description = "Preview without writing (default)",
            DefaultValueFactory = _ => true
        };

        var cmd = new Command("extract-class", "Move named members from a class into a new class file");
        cmd.Aliases.Add("ec");
        cmd.AddAll(typeOpt, membersOpt, newTypeOpt, staticOpt, solutionOpt, outputDirOpt, dryRunOpt);

        cmd.SetHandler(async context =>
        {
            await DaemonCommandExecutor.ExecuteAsync(
                _daemon,
                _operation,
                new ExtractClassRequest(
                    context.ParseResult.GetValue(typeOpt)!,
                    context.ParseResult.GetValue(membersOpt)!
                        .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
                    context.ParseResult.GetValue(newTypeOpt)!,
                    context.ParseResult.GetValue(staticOpt),
                    context.ParseResult.GetValue(outputDirOpt),
                    context.ParseResult.GetValue(solutionOpt),
                    context.ParseResult.GetValue(dryRunOpt)),
                context);
        });

        return cmd;
    }
}
