using System.CommandLine;
using RoslynTools.Cli;
using RoslynTools.Core;
using RoslynTools.Core.Output;
using RoslynTools.Daemon.Rpc;
using RoslynTools.Services;

namespace RoslynTools.Commands;

internal sealed class DoctorCommand(
    DaemonRpcRecoveryCoordinator daemon,
    DoctorOperation operation)
    : IRtCommand, IInspectCommand, IStructuredOutputCommand
{
    private readonly DaemonRpcRecoveryCoordinator _daemon = daemon;
    private readonly DoctorOperation _operation = operation;

    public static RtCommandInfo Info => DoctorCommandDefinition.Info;

    public Command Build()
    {
        var directory = new Option<DirectoryInfo>("--directory")
        {
            Description = "Absolute repository or workspace directory",
            DefaultValueFactory = _ => new DirectoryInfo(System.IO.Directory.GetCurrentDirectory())
        };
        var solution = new Option<string?>("--solution")
        {
            Description = "Explicit .sln or .slnx path; relative paths resolve under --directory"
        };
        var installationOnly = new Option<bool>("--installation-only")
        {
            Description = "Validate the installed CLI, MCP host, Roslyn build host, SDK, and MCP protocol without loading a solution"
        };
        var command = new Command(
            "doctor",
            "Check installation, solution selection, trust, workspace readiness, and limits")
        {
            directory,
            solution,
            installationOnly
        };

        command.SetHandler(async context =>
        {
            var request = new DoctorRequest(
                context.ParseResult.GetValue(directory)!.FullName,
                context.ParseResult.GetValue(solution),
                context.ParseResult.GetValue(installationOnly));
            var result = request.InstallationOnly
                ? await _operation.ExecuteAsync(request, context.GetCancellationToken())
                : await DaemonCommandExecutor.ExecuteTypedAsync(
                    _daemon,
                    _operation,
                    request,
                    context.GetCancellationToken());
            result.Match(
                value =>
                {
                    RtResultRenderer.Write(RtResult<RtResultEnvelope<DoctorResult>>.Ok(value));
                    if (request.InstallationOnly && value.Outcome == "Failed")
                        context.ExitCode = 1;
                },
                error => RtErrorPresenter.Surface(context, error));
        });

        return command;
    }
}
