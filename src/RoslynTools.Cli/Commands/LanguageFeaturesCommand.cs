using System.CommandLine;
using RoslynTools.Cli;
using RoslynTools.Commands.Results;
using RoslynTools.Core;
using RoslynTools.Core.Output;
using RoslynTools.Daemon.Rpc;
using RoslynTools.Services;

namespace RoslynTools.Commands;

/// <summary>Inventories C# language-feature usage and comparable refactoring candidates.</summary>
internal sealed class LanguageFeaturesCommand(
    DaemonRpcRecoveryCoordinator daemon,
    LanguageFeaturesOperation operation) : IRtCommand, IAnalyzeCommand, IStructuredOutputCommand
{
    private readonly DaemonRpcRecoveryCoordinator _daemon = daemon;
    private readonly LanguageFeaturesOperation _operation = operation;

    public static RtCommandInfo Info => LanguageFeaturesCommandDefinition.Info;

    public Command Build()
    {
        var solutionOpt = CommandOptionFactory.CreateSolutionOption("Path to .sln/.slnx");
        var featureOpt = new Option<string?>("--feature")
        {
            Description = "Stable feature ID to inspect, for example collection_expression"
        };
        var categoryOpt = new Option<string?>("--category")
        {
            Description = "Feature category to inspect, for example declaration, expression, or pattern"
        };
        var introducedSinceOpt = new Option<string?>("--introduced-since")
        {
            Description = "Only features introduced in this C# version or later, for example 12 or 14.0"
        };
        var topOpt = new Option<int?>("--top")
        {
            Description = "Return the N most-used matching features; omit or use 0 for all"
        };
        var includeLocationsOpt = new Option<bool>("--include-locations")
        {
            Description = "Include occurrence and refactoring-candidate source locations"
        };
        var includeGeneratedOpt = new Option<bool>("--include-generated")
        {
            Description = "Include generated, intermediate, and auto-generated source documents"
        };
        var refactorableOnlyOpt = new Option<bool>("--refactorable-only")
        {
            Description = "Only return features with mechanically comparable alternatives to review"
        };

        var command = new Command(
            "language-features",
            "Inventory C# language features, density, adoption, and refactoring candidates")
        {
            solutionOpt,
            featureOpt,
            categoryOpt,
            introducedSinceOpt,
            topOpt,
            includeLocationsOpt,
            includeGeneratedOpt,
            refactorableOnlyOpt
        };
        command.Aliases.Add("lang-features");

        command.SetHandler(async context =>
        {
            var request = new LanguageFeaturesRequest(
                context.ParseResult.GetValue(solutionOpt),
                context.ParseResult.GetValue(featureOpt),
                context.ParseResult.GetValue(categoryOpt),
                context.ParseResult.GetValue(introducedSinceOpt),
                context.ParseResult.GetValue(topOpt),
                context.ParseResult.GetValue(includeLocationsOpt),
                context.ParseResult.GetValue(includeGeneratedOpt),
                context.ParseResult.GetValue(refactorableOnlyOpt));

            var result = await DaemonCommandExecutor.ExecuteTypedAsync(
                _daemon,
                _operation,
                request,
                context.GetCancellationToken());
            result.Match(
                value =>
                {
                    RtResultRenderer.Write(RtResult<LanguageFeaturesOutput>.Ok(
                        LanguageFeaturesOutput.From(value)));
                    if (value.Diagnostics.Any(diagnostic =>
                            string.Equals(
                                diagnostic.Severity,
                                "error",
                                StringComparison.OrdinalIgnoreCase)))
                        context.ExitCode = 1;
                },
                error => RtErrorPresenter.Surface(context, error));
        });

        return command;
    }

}
