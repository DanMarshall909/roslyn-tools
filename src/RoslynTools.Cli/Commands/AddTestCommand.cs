using System.CommandLine;
using RoslynTools.Core;
using RoslynTools.Daemon.Rpc;
using RoslynTools.Services;

namespace RoslynTools.Commands;

/// <summary>
/// Command for adding test commands to the project.
/// </summary>
internal sealed class AddTestCommand : IRtCommand, IRefactorCommand
{
    private readonly DaemonRpcRecoveryCoordinator _daemon;
    private readonly AddTestOperation _operation;

    public AddTestCommand(
        DaemonRpcRecoveryCoordinator daemon,
        AddTestOperation operation)
    {
        _daemon = daemon;
        _operation = operation;
    }

    public static RtCommandInfo Info => AddTestCommandDefinition.Info;

    public Command Build()
    {
        // Legacy mode options
        var classOpt = new Option<string?>("--class")
        {
            Description = "Test class name to add methods to"
        };
        var nameOpt = new Option<string?>("--name")
        {
            Description = "Method name for single-test mode"
        };
        var acsOpt = new Option<string?>("--acs")
        {
            Description = "Semicolon-separated acceptance criteria (AC mode)"
        };
        var nestedClassOpt =
            new Option<string?>("--nested-class")
            {
                Description = "Wrap AC-generated methods in a nested class with this name"
            };

        // New command-based mode options
        var commandOpt =
            new Option<string?>("--command")
            {
                Description = "rt command name to scaffold tests for (e.g., ExtractMethod)"
            };
        var scenarioOpt = new Option<string?>("--scenario")
        {
            Description = "Scenario/precondition description (e.g., 'source file as first occurrence')"
        };
        var outcomeOpt = new Option<string?>("--outcome")
        {
            Description = "Expected outcome description (e.g., 'updates call site')"
        };
        var concernOpt = new Option<string?>("--concern")
        {
            Description = "Trait grouping for test organization (e.g., 'SourceFileCallSite')"
        };
        var beforeOpt = new Option<string?>("--before")
        {
            Description = "File with starting code for transformation tests"
        };
        var afterOpt = new Option<string?>("--after")
        {
            Description = "File with ending code for transformation tests"
        };

        // Common options
        var fileOpt = new Option<string?>("--file")
        {
            Description = "Path to the .cs file containing the test class"
        };
        var solutionOpt = CommandOptionFactory.CreateSolutionOption("Path to .sln/.slnx");
        var dryRunOpt = new Option<bool>("--dry-run")
        {
            Description = "Preview without writing (default)",
            DefaultValueFactory = _ => true
        };

        var cmd = new Command("add-test", "Append xUnit test stubs to an existing test class");
        cmd.Aliases.Add("at");
        cmd.AddAll(classOpt, nameOpt, acsOpt, nestedClassOpt, commandOpt, scenarioOpt, outcomeOpt, concernOpt,
            beforeOpt, afterOpt, fileOpt, solutionOpt, dryRunOpt);

        cmd.SetHandler(async ctx =>
        {
            var className = ctx.ParseResult.GetValue(classOpt);
            var name = ctx.ParseResult.GetValue(nameOpt);
            var acs = ctx.ParseResult.GetValue(acsOpt);
            var nestedClass = ctx.ParseResult.GetValue(nestedClassOpt);
            var command = ctx.ParseResult.GetValue(commandOpt);
            var scenario = ctx.ParseResult.GetValue(scenarioOpt);
            var outcome = ctx.ParseResult.GetValue(outcomeOpt);
            var concern = ctx.ParseResult.GetValue(concernOpt);
            var before = ctx.ParseResult.GetValue(beforeOpt);
            var after = ctx.ParseResult.GetValue(afterOpt);
            var file = ctx.ParseResult.GetValue(fileOpt);
            var solution = ctx.ParseResult.GetValue(solutionOpt);
            var dryRun = ctx.ParseResult.GetValue(dryRunOpt);

            var mode = command is null ? AddTestMode.Legacy : AddTestMode.Command;
            await DaemonCommandExecutor.ExecuteAsync(
                _daemon,
                _operation,
                new AddTestRequest(
                    mode,
                    ClassName: className,
                    Name: name,
                    AcceptanceCriteria: acs,
                    NestedClass: nestedClass,
                    Command: command,
                    Scenario: scenario,
                    Outcome: outcome,
                    Concern: concern,
                    BeforePath: before,
                    AfterPath: after,
                    FilePath: file,
                    Solution: solution,
                    DryRun: dryRun),
                ctx);
        });

        return cmd;
    }

}
