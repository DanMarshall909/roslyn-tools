using System.CommandLine;
using RoslynTools.Core;
using RoslynTools.Daemon.Rpc;
using RoslynTools.Services;

namespace RoslynTools.Commands;

/// <summary>Converts console logging to structured logger calls.</summary>
internal sealed class ConvertConsoleLoggingCommand(
    DaemonRpcRecoveryCoordinator daemon,
    ConvertConsoleLoggingOperation operation) : IRtCommand, IRefactorCommand
{
    private readonly DaemonRpcRecoveryCoordinator _daemon = daemon;
    private readonly ConvertConsoleLoggingOperation _operation = operation;

    public static RtCommandInfo Info => ConvertConsoleLoggingCommandDefinition.Info;

    public Command Build()
    {
        var solutionOpt = CommandOptionFactory.CreateSolutionOption("Path to the .sln/.slnx file");
        var dryRunOpt = new Option<bool>("--dry-run")
        {
            Description = "Preview changes without writing to disk"
        };
        var loggerOpt = new Option<string>("--logger")
        {
            Description = "Logger expression to call",
            DefaultValueFactory = _ => "_logger"
        };
        var informationMethodOpt = new Option<string>("--information-method")
        {
            Description = "Method used for Console.Write/WriteLine",
            DefaultValueFactory = _ => "LogInformation"
        };
        var warningMethodOpt = new Option<string>("--warning-method")
        {
            Description = "Method used when warning-level text is inferred",
            DefaultValueFactory = _ => "LogWarning"
        };
        var errorMethodOpt = new Option<string>("--error-method")
        {
            Description = "Method used for Console.Error.Write/WriteLine",
            DefaultValueFactory = _ => "LogError"
        };
        var streamOpt = new Option<string>("--stream")
        {
            Description = "Console stream to rewrite: all, stdout, or stderr",
            DefaultValueFactory = _ => "stderr"
        };
        var excludeOpt = new Option<string[]>("--exclude")
        {
            Description = "Path fragment to exclude; repeat for multiple exclusions",
            AllowMultipleArgumentsPerToken = true
        };
        var noInferLevelOpt = new Option<bool>("--no-infer-level")
        {
            Description = "Disable warning/info/error inference and map stderr to the error method"
        };
        var applyOpt = new Option<bool>("--apply")
        {
            Description = "Write changes to disk. Without this, the command returns a structured review."
        };
        var reviewOpt = new Option<bool>("--review")
        {
            Description = "Summarize matching call sites without writing files or printing a full diff. This is the default mode."
        };
        var injectLoggerOpt = new Option<bool>("--inject-logger")
        {
            Description = "Inject the logger dependency into each containing class before rewriting call sites"
        };
        var loggerDependencyOpt = new Option<string>("--logger-dependency")
        {
            Description = "Logger dependency type template; supports {TypeName} and {TypeFullName}",
            DefaultValueFactory = _ => "ILogger<{TypeName}>"
        };
        var loggerFieldOpt = new Option<string>("--logger-field")
        {
            Description = "Logger field name passed to add-dependency",
            DefaultValueFactory = _ => "_logger"
        };

        var cmd = new Command("convert-console-logging", "Convert Console.Write/WriteLine calls to logger calls");
        cmd.Aliases.Add("ccl");
        cmd.AddAll(solutionOpt, dryRunOpt, loggerOpt, informationMethodOpt, warningMethodOpt, errorMethodOpt, streamOpt,
            excludeOpt, noInferLevelOpt, applyOpt, reviewOpt, injectLoggerOpt, loggerDependencyOpt, loggerFieldOpt);

        cmd.SetHandler(async context =>
        {
            var request = new ConvertConsoleLoggingRequest(
                context.ParseResult.GetValue(solutionOpt),
                context.ParseResult.GetValue(dryRunOpt),
                context.ParseResult.GetValue(applyOpt),
                context.ParseResult.GetValue(reviewOpt),
                context.ParseResult.GetValue(loggerOpt)!,
                context.ParseResult.GetValue(informationMethodOpt)!,
                context.ParseResult.GetValue(warningMethodOpt)!,
                context.ParseResult.GetValue(errorMethodOpt)!,
                context.ParseResult.GetValue(streamOpt)!,
                context.ParseResult.GetValue(excludeOpt) ?? [],
                context.ParseResult.GetValue(noInferLevelOpt),
                context.ParseResult.GetValue(injectLoggerOpt),
                context.ParseResult.GetValue(loggerDependencyOpt)!,
                context.ParseResult.GetValue(loggerFieldOpt)!);
            await DaemonCommandExecutor.ExecuteAsync(_daemon, _operation, request, context);
        });

        return cmd;
    }
}
