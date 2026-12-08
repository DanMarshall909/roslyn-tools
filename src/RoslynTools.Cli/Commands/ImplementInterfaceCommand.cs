using System.CommandLine;
using RoslynTools.Core;
using RoslynTools.Daemon.Rpc;
using RoslynTools.Services;

namespace RoslynTools.Commands;

/// <summary>
/// Implements an interface for a given symbol
/// </summary>
internal sealed class ImplementInterfaceCommand : IRtCommand, IRefactorCommand
{
    private readonly DaemonRpcRecoveryCoordinator _daemon;
    private readonly ImplementInterfaceOperation _operation;

    public ImplementInterfaceCommand(
        DaemonRpcRecoveryCoordinator daemon,
        ImplementInterfaceOperation operation)
    {
        _daemon = daemon;
        _operation = operation;
    }

    public static RtCommandInfo Info => ImplementInterfaceCommandDefinition.Info;

    public Command Build()
    {
        var typeOpt = new Option<string>("--type")
        {
            Description = "Class to add interface stubs to",
            Required = true
        };
        var interfaceOpt =
            new Option<string?>("--interface")
            {
                Description = "Interface to implement (optional; auto-detected if omitted)"
            };
        var solutionOpt = CommandOptionFactory.CreateSolutionOption("Path to .sln/.slnx");
        var dryRunOpt = new Option<bool>("--dry-run")
        {
            Description = "Preview without writing (default)",
            DefaultValueFactory = _ => true
        };

        var cmd = new Command("implement-interface",
            "Generate throw-stub implementations for unimplemented interface members");
        cmd.Aliases.Add("ii");
        cmd.Add(typeOpt);
        cmd.Add(interfaceOpt);
        cmd.Add(solutionOpt);
        cmd.Add(dryRunOpt);

        cmd.SetHandler(async context =>
        {
            await DaemonCommandExecutor.ExecuteAsync(
                _daemon,
                _operation,
                new ImplementInterfaceRequest(
                    context.ParseResult.GetValue(typeOpt)!,
                    context.ParseResult.GetValue(interfaceOpt),
                    context.ParseResult.GetValue(solutionOpt),
                    context.ParseResult.GetValue(dryRunOpt)),
                context);
        });

        return cmd;
    }

}
