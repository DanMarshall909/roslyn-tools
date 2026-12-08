using System.CommandLine;
using System.CommandLine.Invocation;
using RoslynTools.Core;
using RoslynTools.Daemon.Rpc;
using RoslynTools.Services;

namespace RoslynTools.Commands;

/// <summary>
/// Converts a class to be sealed
/// </summary>
internal sealed class MakeSealedCommand(
    DaemonRpcRecoveryCoordinator daemon,
    MakeSealedOperation operation) : IRtCommand, IRefactorCommand
{
    private readonly DaemonRpcRecoveryCoordinator _daemon = daemon;
    private readonly MakeSealedOperation _operation = operation;

    // Stryker disable all
    public static RtCommandInfo Info => MakeSealedCommandDefinition.Info;
    // Stryker restore all

    // Stryker disable all
    public Command Build()
    {
        var typeOpt = CommandOptionFactory.CreateTypeOption("--type", "Class to seal");
        var binder = RtCommandFlagBinder.Create()
            .WithSolution();
        var dryRunOpt = new Option<bool>("--dry-run")
        {
            Description = "Preview without writing (default)",
            DefaultValueFactory = _ => true
        };
        var applyOpt = new Option<bool>("--apply")
        {
            Description = "Apply the sealed modifier to disk"
        };

        var cmd = new Command("make-sealed", "Add the sealed modifier to a class that has no derived types");
        cmd.Aliases.Add("ms");
        cmd.AddAll(typeOpt, dryRunOpt, applyOpt);
        binder.AddTo(cmd);
        CommandOptionFactory.RejectConflictingApplyAndDryRun(cmd, dryRunOpt, applyOpt);

        cmd.SetHandler(async ctx =>
        {
            var req = binder.Bind(ctx.ParseResult, f =>
                new MakeSealedCliRequest(
                    ctx.ParseResult.GetValue(typeOpt)!,
                    f.SolutionPath,
                    !ctx.ParseResult.GetValue(applyOpt)));
            await ExecuteThroughDaemonAsync(new MakeSealedRequest(req.Type, req.SolutionPath, req.DryRun), ctx);
        });

        return cmd;
    }
    // Stryker restore all

    private async Task ExecuteThroughDaemonAsync(MakeSealedRequest request, RtInvocationContext context)
    {
        await DaemonCommandExecutor.ExecuteAsync(
            _daemon,
            _operation,
            request,
            context);
    }

    private sealed record MakeSealedCliRequest(
        string Type,
        string? SolutionPath,
        bool DryRun) : ISupportsSolutionOption;
}
