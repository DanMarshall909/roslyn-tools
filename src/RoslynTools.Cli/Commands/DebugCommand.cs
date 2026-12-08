using System.CommandLine;
using RoslynTools.Cli;
using RoslynTools.Commands.Results;
using RoslynTools.Core;
using RoslynTools.Core.Output;
using RoslynTools.Services;

namespace RoslynTools.Commands;

internal sealed class DebugCommand(DebugOperation operation) : IRtCommand, IStructuredOutputCommand, ITraceAnalyzeCommand
{
    private readonly DebugOperation _operation = operation;

    public static RtCommandInfo Info => DebugCommandDefinition.Info;

    public Command Build()
    {
        var traceArg = new Argument<string>("trace")
        {
            Description = "Path to a JSONL trace or JSON array of LLM debugger events"
        };
        var fromOpt = new Option<int>("--from")
        {
            Description = "First event index to display",
            DefaultValueFactory = _ => 1
        };
        var limitOpt = new Option<int>("--limit")
        {
            Description = "Maximum number of events to display; use 0 for all events",
            DefaultValueFactory = _ => 100
        };
        var breakOnlyOpt = new Option<bool>("--break-only")
        {
            Description = "Display only events that match a breakpoint"
        };
        var breakOpt = new Option<string[]>("--break")
        {
            Description = "Breakpoint expression: event:<type>, tool:<name>, text:<value>, or file:<value>",
            AllowMultipleArgumentsPerToken = false
        };
        var assertOpt = new Option<string[]>("--assert")
        {
            Description = "Assertion expression: no-tool:<name>, requires-event:<type>, max-events:<n>, or no-text:<value>",
            AllowMultipleArgumentsPerToken = false
        };

        var cmd = new Command("debug", "Inspect a recorded LLM trace timeline with breakpoints and assertions")
        {
            traceArg,
            fromOpt,
            limitOpt,
            breakOnlyOpt,
            breakOpt,
            assertOpt
        };

        cmd.SetHandler(async ctx =>
        {
            var trace = ctx.ParseResult.GetValue(traceArg)!;
            var from = ctx.ParseResult.GetValue(fromOpt);
            var limit = ctx.ParseResult.GetValue(limitOpt);
            var breakOnly = ctx.ParseResult.GetValue(breakOnlyOpt);
            var breakpoints = ctx.ParseResult.GetValue(breakOpt) ?? [];
            var assertions = ctx.ParseResult.GetValue(assertOpt) ?? [];

            var result = await _operation.ExecuteAsync(new DebugRequest(
                trace,
                from,
                limit,
                breakpoints,
                assertions,
                breakOnly), ctx.GetCancellationToken());

            result.Match(
                report =>
                {
                    RtResultRenderer.Write(RtResult<DebugResult>.Ok(DebugResult.FromReport(report)));

                    if (report.Assertions.Any(assertion => !assertion.Passed))
                        ctx.ExitCode = 2;
                },
                error => RtErrorPresenter.Surface(ctx, error));
        });

        return cmd;
    }
}
