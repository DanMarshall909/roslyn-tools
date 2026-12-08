using System.CommandLine;
using RoslynTools.Core;
using RoslynTools.Daemon.Rpc;
using RoslynTools.Services;

namespace RoslynTools.Commands;

/// <summary>
/// Extracts an interface from the solution.
/// </summary>
internal sealed class ExtractInterfaceCommand(
    DaemonRpcRecoveryCoordinator daemon,
    ExtractInterfaceOperation operation) : IRtCommand, IRefactorCommand
{
    private readonly DaemonRpcRecoveryCoordinator _daemon = daemon;
    private readonly ExtractInterfaceOperation _operation = operation;
    public static RtCommandInfo Info => ExtractInterfaceCommandDefinition.Info;

    public Command Build()
    {
        var typeOpt = new Option<string>("--type")
        {
            Description = "Class to extract interface from",
            Required = true
        };
        var solutionOpt = CommandOptionFactory.CreateSolutionOption("Path to .sln/.slnx");
        var outputDirOpt = new Option<string?>("--output-dir")
        {
            Description = "Directory for the new interface file"
        };
        var namespaceOpt = new Option<string?>("--namespace")
        {
            Description = "Namespace override for the interface"
        };
        var dryRunOpt = new Option<bool>("--dry-run")
        {
            Description = "Preview without writing (default)",
            DefaultValueFactory = _ => true
        };

        var cmd = new Command("extract-interface", "Generate IXxx interface from a class's public members");
        cmd.Aliases.Add("ei");
        cmd.AddAll(typeOpt, solutionOpt, outputDirOpt, namespaceOpt, dryRunOpt);

        cmd.SetHandler(async context =>
        {
            await DaemonCommandExecutor.ExecuteAsync(
                _daemon,
                _operation,
                new ExtractInterfaceRequest(
                    context.ParseResult.GetValue(typeOpt)!,
                    context.ParseResult.GetValue(outputDirOpt),
                    context.ParseResult.GetValue(namespaceOpt),
                    context.ParseResult.GetValue(solutionOpt),
                    context.ParseResult.GetValue(dryRunOpt)),
                context);
        });

        return cmd;
    }
}
