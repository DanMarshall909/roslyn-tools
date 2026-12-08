using System.CommandLine;
using RoslynTools.Cli;
using RoslynTools.Commands.Results;
using RoslynTools.Core;
using RoslynTools.Core.Output;
using RoslynTools.Daemon.Rpc;
using RoslynTools.Services;

namespace RoslynTools.Commands;

/// <summary>
/// Identifies duplicate symbols in the current file
/// </summary>
internal sealed class FindDuplicatesCommand(DaemonRpcRecoveryCoordinator daemon, FindDuplicatesOperation operation) : IRtCommand, IStructuredOutputCommand, IAnalyzeCommand
{
    private readonly DaemonRpcRecoveryCoordinator _daemon = daemon;
    private readonly FindDuplicatesOperation _operation = operation;
    public static RtCommandInfo Info => FindDuplicatesCommandDefinition.Info;

    public Command Build()
    {
        var solutionOpt = CommandOptionFactory.CreateSolutionOption("Path to .sln/.slnx");
        var minStatementsOpt = new Option<int>("--min-statements")
        {
            Description = "Minimum number of statements in a duplicate window",
            DefaultValueFactory = _ => 3
        };
        var minOccurrencesOpt =
            new Option<int>("--min-occurrences")
            {
                Description = "Minimum number of occurrences to report a group",
                DefaultValueFactory = _ => 2
            };
        var scopeOpt = new Option<string?>("--scope")
        {
            Description = "Project name or namespace prefix to restrict search to"
        };
        var includeTestsOpt =
            new Option<bool>("--include-tests")
            {
                Description = "Include test projects (excluded by default)",
                DefaultValueFactory = _ => false
            };
        var maxStatementsOpt = new Option<int>("--max-statements")
        {
            Description = "Hard cap on duplicate window size",
            DefaultValueFactory = _ => 40
        };

        var cmd = new Command("find-duplicates", "Report exact-clone code blocks repeated across the solution");
        cmd.Aliases.Add("fd");
        cmd.Add(solutionOpt);
        cmd.Add(minStatementsOpt);
        cmd.Add(minOccurrencesOpt);
        cmd.Add(scopeOpt);
        cmd.Add(includeTestsOpt);
        cmd.Add(maxStatementsOpt);

        cmd.SetHandler(async context =>
        {
            var request = new FindDuplicatesRequest(
                context.ParseResult.GetValue(solutionOpt),
                context.ParseResult.GetValue(minStatementsOpt),
                context.ParseResult.GetValue(minOccurrencesOpt),
                context.ParseResult.GetValue(scopeOpt),
                context.ParseResult.GetValue(includeTestsOpt),
                context.ParseResult.GetValue(maxStatementsOpt));
            var result = await DaemonCommandExecutor.ExecuteTypedAsync(
                _daemon,
                _operation,
                request,
                context.GetCancellationToken());
            result.Match(
                report => RtResultRenderer.Write(RtResult<FindDuplicatesResult>.Ok(
                    FindDuplicatesResult.FromGroups(
                        report.Groups,
                        report.SolutionDirectory,
                        report.SolutionPath))),
                error => RtErrorPresenter.Surface(context, error));
        });

        return cmd;
    }
}
