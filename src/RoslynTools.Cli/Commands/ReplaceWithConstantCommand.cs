using System.CommandLine;
using RoslynTools.Core;
using RoslynTools.Daemon.Rpc;
using RoslynTools.Services;

namespace RoslynTools.Commands;

/// <summary>
/// Replaces the string literals that repeat an existing const string's value with the constant
/// </summary>
internal sealed class ReplaceWithConstantCommand : IRtCommand, IRefactorCommand
{
    private readonly DaemonRpcRecoveryCoordinator _daemon;
    private readonly ReplaceWithConstantOperation _operation;

    public ReplaceWithConstantCommand(
        DaemonRpcRecoveryCoordinator daemon,
        ReplaceWithConstantOperation operation)
    {
        _daemon = daemon;
        _operation = operation;
    }

    public static RtCommandInfo Info => ReplaceWithConstantCommandDefinition.Info;

    public Command Build()
    {
        var constantOpt = CommandOptionFactory.CreateStringOption(
            "--constant",
            "The const string to use, e.g. Namespace.Type.Name (a unique trailing part is enough)");
        var pathOpt = new Option<string[]>("--path")
        {
            Description = "Only search files under this path; repeat for several",
            AllowMultipleArgumentsPerToken = true
        };
        var includeOpt = new Option<string[]>("--include")
        {
            Description = "Replace only these candidates, by the ids a dry run lists; repeat for several",
            AllowMultipleArgumentsPerToken = true
        };
        var excludeOpt = new Option<string[]>("--exclude")
        {
            Description = "Leave these alone: candidate ids from a dry run, or a file or folder; repeat for several",
            AllowMultipleArgumentsPerToken = true
        };
        var reviewedOpt = new Option<string?>("--reviewed")
        {
            Description = "The review token from a dry run with the same options; required to apply, and refused if the candidates or the choices changed since"
        };
        var allowPartialOpt = new Option<bool>("--allow-partial")
        {
            Description = "Apply even though part of the workspace did not load (its files were not searched)"
        };
        var solutionOpt = CommandOptionFactory.CreateSolutionOption();
        var dryRunOpt = CommandOptionFactory.CreateDryRunOption();

        var cmd = new Command(
            "replace-with-constant",
            "Replace string literals with an existing const string of the same value, listing every candidate for review");
        cmd.Aliases.Add("rwc");
        cmd.AddAll(constantOpt, pathOpt, includeOpt, excludeOpt, reviewedOpt, allowPartialOpt, solutionOpt, dryRunOpt);

        cmd.SetHandler(async context =>
        {
            var request = new ReplaceWithConstantRequest(
                context.ParseResult.GetValue(constantOpt)!,
                context.ParseResult.GetValue(solutionOpt),
                context.ParseResult.GetValue(pathOpt) ?? [],
                context.ParseResult.GetValue(includeOpt) ?? [],
                context.ParseResult.GetValue(excludeOpt) ?? [],
                context.ParseResult.GetValue(reviewedOpt),
                context.ParseResult.GetValue(allowPartialOpt),
                context.ParseResult.GetValue(dryRunOpt));
            await DaemonCommandExecutor.ExecuteAsync(_daemon, _operation, request, context);
        });

        return cmd;
    }
}
