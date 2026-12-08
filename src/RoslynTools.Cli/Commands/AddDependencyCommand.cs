using System.CommandLine;
using System.CommandLine.Invocation;
using RoslynTools.Core;
using RoslynTools.Daemon.Rpc;
using RoslynTools.Services;

namespace RoslynTools.Commands;

/// <summary>
/// Command for adding dependencies to a solution.
/// </summary>
internal sealed class AddDependencyCommand(
    DaemonRpcRecoveryCoordinator daemon,
    AddDependencyOperation operation) : IRtCommand, IRefactorCommand
{
    private readonly DaemonRpcRecoveryCoordinator _daemon = daemon;
    private readonly AddDependencyOperation _operation = operation;

    public static RtCommandInfo Info => AddDependencyCommandDefinition.Info;

    public Command Build()
    {
        var typeOpt = new Option<string>("--type")
        {
            Description = "Target class name",
            Required = true
        };
        var depOpt = new Option<string>("--dependency")
        {
            Description = "Dependency type to inject (e.g. IEmailService)",
            Required = true
        };
        var fieldOpt =
            CommandOptionFactory.CreateFieldOption("--field", "Field name override (default: derived from type)");
        var solutionOpt = CommandOptionFactory.CreateSolutionOption("Path to .sln/.slnx");
        var dryRunOpt = new Option<bool>("--dry-run")
        {
            Description = "Preview without writing (default)",
            DefaultValueFactory = _ => true
        };
        var applyOpt = new Option<bool>("--apply")
        {
            Description = "Apply the constructor change to disk"
        };

        var cmd = new Command("add-dependency", "Inject a constructor dependency into a class");
        cmd.Aliases.Add("ad");
        cmd.AddAll(typeOpt, depOpt, fieldOpt, solutionOpt, dryRunOpt, applyOpt);
        CommandOptionFactory.RejectConflictingApplyAndDryRun(cmd, dryRunOpt, applyOpt);

        cmd.SetHandler(async context =>
        {
            var request = new AddDependencyRequest(
                context.ParseResult.GetValue(typeOpt)!,
                context.ParseResult.GetValue(depOpt)!,
                context.ParseResult.GetValue(fieldOpt),
                context.ParseResult.GetValue(solutionOpt),
                !context.ParseResult.GetValue(applyOpt));
            await ExecuteThroughDaemonAsync(request, context);
        });

        return cmd;
    }

    private async Task ExecuteThroughDaemonAsync(AddDependencyRequest request, RtInvocationContext context)
    {
        await DaemonCommandExecutor.ExecuteAsync(
            _daemon,
            _operation,
            request,
            context);
    }
}
