using System.CommandLine;
using RoslynTools.Cli;
using RoslynTools.Commands.Results;
using RoslynTools.Core;
using RoslynTools.Core.Output;
using RoslynTools.Daemon.Rpc;
using RoslynTools.Services;

namespace RoslynTools.Commands;

/// <summary>
/// Command for analyzing an interface for issues.
/// </summary>
internal sealed class AnalyzeInterfaceCommand(DaemonRpcRecoveryCoordinator daemon, AnalyzeInterfaceOperation operation) : IRtCommand, IStructuredOutputCommand, IAnalyzeCommand
{
    private readonly DaemonRpcRecoveryCoordinator _daemon = daemon;
    private readonly AnalyzeInterfaceOperation _operation = operation;
    public static RtCommandInfo Info => AnalyzeInterfaceCommandDefinition.Info;

    public Command Build()
    {
        var interfaceArg = new Argument<string>("interface")
        {
            Description = "Interface symbol to analyze"
        };
        var solutionOpt = CommandOptionFactory.CreateSolutionOption("Path to the .sln/.slnx file");
        var scopeOpt = new Option<string?>("--scope")
        {
            Description = "Project name or namespace prefix to restrict analysis"
        };
        var includeTestsOpt = new Option<bool>("--include-tests")
        {
            Description = "Include test projects in results",
            DefaultValueFactory = _ => false
        };
        var suggestOpt = new Option<bool>("--suggest")
        {
            Description = "Augment output with advisory minimal replacement interface suggestions per consumer",
            DefaultValueFactory = _ => false
        };

        var cmd = new Command("analyze-interface", "Group interface consumers by the exact members they use");
        cmd.Add(interfaceArg);
        cmd.Add(solutionOpt);
        cmd.Add(scopeOpt);
        cmd.Add(includeTestsOpt);
        cmd.Add(suggestOpt);

        cmd.SetHandler(async context =>
        {
            var request = new AnalyzeInterfaceRequest(
                context.ParseResult.GetValue(interfaceArg)!,
                context.ParseResult.GetValue(solutionOpt),
                context.ParseResult.GetValue(scopeOpt),
                context.ParseResult.GetValue(includeTestsOpt),
                context.ParseResult.GetValue(suggestOpt));
            var result = await DaemonCommandExecutor.ExecuteTypedAsync(
                _daemon,
                _operation,
                request,
                context.GetCancellationToken());
            result.Match(
                report => RtResultRenderer.Write(RtResult<AnalyzeInterfaceResult>.Ok(
                    AnalyzeInterfaceResult.FromReport(report, request.Suggest))),
                error => RtErrorPresenter.Surface(context, error));
        });

        return cmd;
    }
}
