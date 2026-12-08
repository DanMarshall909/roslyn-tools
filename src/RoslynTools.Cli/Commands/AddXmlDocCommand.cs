using System.CommandLine;
using RoslynTools.Core;
using RoslynTools.Daemon.Rpc;
using RoslynTools.Services;

namespace RoslynTools.Commands;

/// <summary>
/// Command for adding XML documentation to the project.
/// </summary>
internal sealed class AddXmlDocCommand(
    DaemonRpcRecoveryCoordinator daemon,
    AddXmlDocOperation operation) : IRtCommand, IRefactorCommand
{
    private readonly DaemonRpcRecoveryCoordinator _daemon = daemon;
    private readonly AddXmlDocOperation _operation = operation;

    public static RtCommandInfo Info => AddXmlDocCommandDefinition.Info;

    public Command Build()
    {
        var fromJsonOpt = new Option<FileInfo>("--from-json")
        {
            Description = "JSON file mapping FQN → summary string",
            Required = true
        };
        var solutionOpt = CommandOptionFactory.CreateSolutionOption();
        var dryRunOpt = CommandOptionFactory.CreateDryRunOption();

        var cmd = new Command("add-xml-doc", "Insert XML <summary> doc comments from a JSON map");
        cmd.Aliases.Add("xmldoc");
        cmd.AddAll(fromJsonOpt, solutionOpt, dryRunOpt);

        cmd.SetHandler(async context =>
        {
            var fromJson = context.ParseResult.GetValue(fromJsonOpt)!;
            var request = new AddXmlDocRequest(
                fromJson.FullName,
                context.ParseResult.GetValue(solutionOpt),
                context.ParseResult.GetValue(dryRunOpt),
                Directory.GetCurrentDirectory());
            await DaemonCommandExecutor.ExecuteAsync(
                _daemon,
                _operation,
                request,
                context);
        });

        return cmd;
    }
}
