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
        var pathOpt = new Option<string[]>(
            "--path",
            "Only replace literals in files under this path; repeat for several")
        {
            AllowMultipleArgumentsPerToken = true
        };
        var excludeOpt = new Option<string[]>(
            "--exclude",
            "Leave a site alone: file:line, or a file or folder; repeat for several")
        {
            AllowMultipleArgumentsPerToken = true
        };
        var solutionOpt = CommandOptionFactory.CreateSolutionOption();
        var dryRunOpt = CommandOptionFactory.CreateDryRunOption();

        var cmd = new Command(
            "replace-with-constant",
            "Replace string literals with an existing const string of the same value, listing every site for review");
        cmd.AddAlias("rwc");
        cmd.AddAll(constantOpt, pathOpt, excludeOpt, solutionOpt, dryRunOpt);

        cmd.SetHandler(async context =>
        {
            var request = new ReplaceWithConstantRequest(
                context.ParseResult.GetValueForOption(constantOpt)!,
                context.ParseResult.GetValueForOption(solutionOpt),
                context.ParseResult.GetValueForOption(pathOpt) ?? [],
                context.ParseResult.GetValueForOption(excludeOpt) ?? [],
                context.ParseResult.GetValueForOption(dryRunOpt));
            await DaemonCommandExecutor.ExecuteAsync(_daemon, _operation, request, context);
        });

        return cmd;
    }
}
