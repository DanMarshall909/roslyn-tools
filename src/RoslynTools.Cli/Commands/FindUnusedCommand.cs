using System.CommandLine;
using RoslynTools.Cli;
using RoslynTools.Commands.Results;
using RoslynTools.Core;
using RoslynTools.Core.Output;
using RoslynTools.Daemon.Rpc;
using RoslynTools.Services;

namespace RoslynTools.Commands;

/// <summary>
/// Identifies unused commands in the current file
/// </summary>
internal sealed class FindUnusedCommand(
    DaemonRpcRecoveryCoordinator daemon,
    FindUnusedOperation operation) : IRtCommand, IInspectCommand
{
    private readonly DaemonRpcRecoveryCoordinator _daemon = daemon;
    private readonly FindUnusedOperation _operation = operation;
    public static RtCommandInfo Info => FindUnusedCommandDefinition.Info;
    public Command Build()
    {
        var binder = RtCommandFlagBinder.Create()
            .WithSolution("Path to .sln/.slnx");
        var scopeOpt = new Option<string?>("--scope")
        {
            Description = "Filter: types, methods, or all (default: all)"
        };
        var profileOpt = new Option<bool>("--profile")
        {
            Description = "Report where the run spent its time and how many reference searches it issued"
        };

        var cmd = new Command("find-unused", "Report types and methods with no references (dead code)");
        cmd.Aliases.Add("unused");
        cmd.Add(scopeOpt);
        cmd.Add(profileOpt);
        binder.AddTo(cmd);

        cmd.SetHandler(async ctx =>
        {
            var scope = ctx.ParseResult.GetValue(scopeOpt);
            var profile = ctx.ParseResult.GetValue(profileOpt);
            var req = binder.Bind(
                ctx.ParseResult, f => new FindUnusedCliRequest(f.SolutionPath, scope, profile));

            var result = await DaemonCommandExecutor.ExecuteTypedAsync(
                _daemon,
                _operation,
                new FindUnusedRequest(req.SolutionPath, req.Scope ?? "all", req.Profile),
                ctx.GetCancellationToken());
            result.Match(
                value => RtResultRenderer.Write(RtResult<FindUnusedEnvelopeResult>.Ok(new FindUnusedEnvelopeResult(value))),
                error => RtErrorPresenter.Surface(ctx, error));
        });

        return cmd;
    }

    private sealed record FindUnusedCliRequest(string? SolutionPath, string? Scope, bool Profile)
        : ISupportsSolutionOption;
}
