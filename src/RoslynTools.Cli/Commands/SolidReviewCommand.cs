using System.CommandLine;

using RoslynTools.Cli;
using RoslynTools.Commands.Results;
using RoslynTools.Core;
using RoslynTools.Core.Output;
using RoslynTools.Services.SemanticReview;

namespace RoslynTools.Commands;

internal sealed class SolidReviewCommand(
    SolidReviewOperation operation) : IRtCommand, IStructuredOutputCommand, IAnalyzeCommand
{
    private readonly SolidReviewOperation _operation = operation;

    public static RtCommandInfo Info => SolidReviewCommandDefinition.Info;

    public Command Build()
    {
        var solutionOpt = CommandOptionFactory.CreateSolutionOption("Path to .sln/.slnx");
        var principleOpt = new Option<string>("--principle")
        {
            Description = "SOLID principle to review: SRP, ISP, DIP, OCP, LSP, or all",
            DefaultValueFactory = _ => "all"
        };
        var minMethodsOpt = new Option<int>("--min-methods")
        {
            Description = "Minimum public method count for an SRP candidate",
            DefaultValueFactory = _ => 10
        };
        var minDepsOpt = new Option<int>("--min-deps")
        {
            Description = "Minimum injected dependency count for an SRP candidate",
            DefaultValueFactory = _ => 5
        };
        var minMembersOpt = new Option<int>("--min-members")
        {
            Description = "Minimum declared interface member count for an ISP candidate",
            DefaultValueFactory = _ => 7
        };
        var minBranchesOpt = new Option<int>("--min-branches")
        {
            Description = "Minimum concrete-type branches for an OCP candidate",
            DefaultValueFactory = _ => 2
        };
        var providerOpt = new Option<string>("--provider")
        {
            Description = "Semantic review provider",
            DefaultValueFactory = _ => "typesafe"
        };
        var modelOpt = new Option<string>("--model")
        {
            Description = "Provider model identifier",
            DefaultValueFactory = _ => "jev-latest"
        };
        var maxCandidatesOpt = new Option<int>("--max-candidates")
        {
            Description = "Maximum candidates to prepare or review (1-100)",
            DefaultValueFactory = _ => 20
        };
        var dryRunOpt = new Option<bool>("--dry-run")
        {
            Description = "Explicitly preview bounded payload metadata without transmitting source"
        };
        var transmitSourceOpt = new Option<bool>("--transmit-source")
        {
            Description = "Transmit bounded sanitized candidate source to the selected provider"
        };

        var command = new Command(
            "solid-review",
            "Rank deterministic SOLID candidates with bounded advisory semantic review");
        command.AddAll(
            solutionOpt,
            principleOpt,
            minMethodsOpt,
            minDepsOpt,
            minMembersOpt,
            minBranchesOpt,
            providerOpt,
            modelOpt,
            maxCandidatesOpt,
            dryRunOpt,
            transmitSourceOpt);

        command.SetHandler(async context =>
        {
            var request = new SolidReviewRequest(
                context.ParseResult.GetValue(solutionOpt),
                context.ParseResult.GetValue(principleOpt)!,
                context.ParseResult.GetValue(minMethodsOpt),
                context.ParseResult.GetValue(minDepsOpt),
                context.ParseResult.GetValue(minMembersOpt),
                context.ParseResult.GetValue(minBranchesOpt),
                context.ParseResult.GetValue(providerOpt)!,
                context.ParseResult.GetValue(modelOpt)!,
                context.ParseResult.GetValue(maxCandidatesOpt),
                context.ParseResult.GetValue(dryRunOpt),
                context.ParseResult.GetValue(transmitSourceOpt));
            var result = await _operation.ExecuteAsync(
                request,
                context.GetCancellationToken());
            result.Match(
                value =>
                {
                    RtResultRenderer.Write(RtResult<SolidReviewOutput>.Ok(new SolidReviewOutput(value)));
                    if (value.Outcome is "Partial" or "Failed")
                        context.ExitCode = 1;
                },
                error => RtErrorPresenter.Surface(context, error));
        });

        return command;
    }
}
