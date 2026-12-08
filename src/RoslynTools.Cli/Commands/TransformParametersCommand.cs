using System.CommandLine;
using RoslynTools.Core;
using RoslynTools.Daemon.Rpc;
using RoslynTools.Services;

namespace RoslynTools.Commands;

/// <summary>
/// A command for transforming parameters.
/// </summary>
internal sealed class TransformParametersCommand(
    DaemonRpcRecoveryCoordinator daemon,
    TransformParametersOperation operation) : IRtCommand, IRefactorCommand
{
    private readonly DaemonRpcRecoveryCoordinator _daemon = daemon;
    private readonly TransformParametersOperation _operation = operation;

    public static RtCommandInfo Info => TransformParametersCommandDefinition.Info;

    public Command Build()
    {
        var methodOpt =
            new Option<string>("--method")
            {
                Description = "Dot-separated TypeName.MethodName, e.g. OrderService.PlaceOrder",
                Required = true
            };
        var newTypeOpt = new Option<string?>("--new-type")
        {
            Description = "Name of the record to generate, e.g. PlaceOrderArgs"
        };
        var existingTypeOpt = new Option<string?>("--existing-type")
        {
            Description = "Fully-qualified name of an existing type to reuse, e.g. MyApp.PlaceOrderArgs"
        };
        var solutionOpt = CommandOptionFactory.CreateSolutionOption("Path to the .sln file. Auto-detected if omitted.");
        var dryRunOpt = new Option<bool>("--dry-run")
        {
            Description = "Preview changes without writing to disk (default).",
            DefaultValueFactory = _ => true
        };

        var cmd = new Command("transform-parameters",
            "Extract method parameters into a new record and update all call sites.")
        {
            methodOpt, newTypeOpt, existingTypeOpt, solutionOpt, dryRunOpt
        };
        cmd.Aliases.Add("tp");

        cmd.SetHandler(async context =>
        {
            await DaemonCommandExecutor.ExecuteAsync(
                _daemon,
                _operation,
                new TransformParametersRequest(
                    context.ParseResult.GetValue(methodOpt)!,
                    context.ParseResult.GetValue(newTypeOpt),
                    context.ParseResult.GetValue(existingTypeOpt),
                    context.ParseResult.GetValue(solutionOpt),
                    context.ParseResult.GetValue(dryRunOpt)),
                context);
        });

        return cmd;
    }
}
