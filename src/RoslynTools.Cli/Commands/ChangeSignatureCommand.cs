using System.CommandLine;
using RoslynTools.Core;
using RoslynTools.Daemon.Rpc;
using RoslynTools.Services;

namespace RoslynTools.Commands;

/// <summary>
/// Command for changing the signature of a command.
/// </summary>
internal sealed class ChangeSignatureCommand(
    DaemonRpcRecoveryCoordinator daemon,
    ChangeSignatureOperation operation) : IRtCommand, IRefactorCommand
{
    private readonly DaemonRpcRecoveryCoordinator _daemon = daemon;
    private readonly ChangeSignatureOperation _operation = operation;

    public static RtCommandInfo Info => ChangeSignatureCommandDefinition.Info;

    public Command Build()
    {
        var methodSpecArg =
            new Argument<string>("methodSpec")
            {
                Description = "Method spec, e.g. MyApp.Services.OrderService.PlaceOrder"
            };
        var oldNameArg = new Argument<string>("oldName")
        {
            Description = "Existing parameter name."
        };
        var newNameArg = new Argument<string>("newName")
        {
            Description = "Replacement parameter name."
        };
        var solutionOpt = CommandOptionFactory.CreateSolutionOption();
        var dryRunOpt = CommandOptionFactory.CreateDryRunOption();

        var renameParam = new Command("rename-param", "Rename a method parameter and update named-argument call sites.")
        {
            methodSpecArg,
            oldNameArg,
            newNameArg,
            solutionOpt,
            dryRunOpt
        };

        renameParam.SetHandler(async context =>
        {
            var methodSpec = context.ParseResult.GetValue(methodSpecArg)!;
            var oldName = context.ParseResult.GetValue(oldNameArg);
            var newName = context.ParseResult.GetValue(newNameArg);
            var solution = context.ParseResult.GetValue(solutionOpt);
            var dryRun = context.ParseResult.GetValue(dryRunOpt);

            await ExecuteAsync(
                new ChangeSignatureRequest(
                    ChangeSignatureMode.RenameParam,
                    methodSpec,
                    OldName: oldName,
                    NewName: newName,
                    Solution: solution,
                    DryRun: dryRun),
                context);
        });

        // ── reorder ────────────────────────────────────────────────────────────
        var reorderMethodSpecArg =
            new Argument<string>("methodSpec")
            {
                Description = "Method spec, e.g. MyApp.Services.OrderService.PlaceOrder"
            };
        var orderArg = new Argument<string>("order")
        {
            Description = "Comma-separated new parameter order: indices (\"2,0,1\") or names (\"c,a,b\")."
        };
        var reorderSolutionOpt = CommandOptionFactory.CreateSolutionOption();
        var reorderDryRunOpt = CommandOptionFactory.CreateDryRunOption();

        var reorder = new Command("reorder", "Reorder method parameters and update all call sites.")
        {
            reorderMethodSpecArg,
            orderArg,
            reorderSolutionOpt,
            reorderDryRunOpt
        };

        reorder.SetHandler(async context =>
        {
            var methodSpec = context.ParseResult.GetValue(reorderMethodSpecArg)!;
            var orderRaw = context.ParseResult.GetValue(orderArg)!;
            var solution = context.ParseResult.GetValue(reorderSolutionOpt);
            var dryRun = context.ParseResult.GetValue(reorderDryRunOpt);

            var newOrder = orderRaw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            await ExecuteAsync(
                new ChangeSignatureRequest(
                    ChangeSignatureMode.Reorder,
                    methodSpec,
                    Order: newOrder,
                    Solution: solution,
                    DryRun: dryRun),
                context);
        });

        // ── add-param ──────────────────────────────────────────────────────────
        var addMethodSpecArg =
            new Argument<string>("methodSpec")
            {
                Description = "Method spec, e.g. MyApp.Services.OrderService.PlaceOrder"
            };
        var paramSpecArg = new Argument<string>("paramSpec")
        {
            Description = "Parameter declaration, e.g. \"int timeout = 30\""
        };
        var afterOpt = new Option<string?>("--after")
        {
            Description = "Insert the new parameter immediately after this existing parameter name."
        };
        var addSolutionOpt = CommandOptionFactory.CreateSolutionOption();
        var addDryRunOpt = CommandOptionFactory.CreateDryRunOption();

        var addParam = new Command("add-param", "Add a parameter to a method signature (must have a default value).")
        {
            addMethodSpecArg,
            paramSpecArg,
            afterOpt,
            addSolutionOpt,
            addDryRunOpt
        };

        addParam.SetHandler(async context =>
        {
            var methodSpec = context.ParseResult.GetValue(addMethodSpecArg)!;
            var paramSpec = context.ParseResult.GetValue(paramSpecArg);
            var after = context.ParseResult.GetValue(afterOpt);
            var solution = context.ParseResult.GetValue(addSolutionOpt);
            var dryRun = context.ParseResult.GetValue(addDryRunOpt);

            await ExecuteAsync(
                new ChangeSignatureRequest(
                    ChangeSignatureMode.AddParam,
                    methodSpec,
                    ParamSpec: paramSpec,
                    After: after,
                    Solution: solution,
                    DryRun: dryRun),
                context);
        });

        // ── remove-param ───────────────────────────────────────────────────────
        var removeMethodSpecArg =
            new Argument<string>("methodSpec")
            {
                Description = "Method spec, e.g. MyApp.Services.OrderService.PlaceOrder"
            };
        var paramNameArg = new Argument<string>("paramName")
        {
            Description = "Name of the parameter to remove."
        };
        var forceOpt = new Option<bool>("--force")
        {
            Description = "Remove even if the parameter has no default value."
        };
        var removeSolutionOpt = CommandOptionFactory.CreateSolutionOption();
        var removeDryRunOpt = CommandOptionFactory.CreateDryRunOption();

        var removeParam = new Command("remove-param",
            "Remove a parameter from a method signature and update all call sites.")
        {
            removeMethodSpecArg,
            paramNameArg,
            forceOpt,
            removeSolutionOpt,
            removeDryRunOpt
        };

        removeParam.SetHandler(async context =>
        {
            var methodSpec = context.ParseResult.GetValue(removeMethodSpecArg)!;
            var paramName = context.ParseResult.GetValue(paramNameArg);
            var force = context.ParseResult.GetValue(forceOpt);
            var solution = context.ParseResult.GetValue(removeSolutionOpt);
            var dryRun = context.ParseResult.GetValue(removeDryRunOpt);

            await ExecuteAsync(
                new ChangeSignatureRequest(
                    ChangeSignatureMode.RemoveParam,
                    methodSpec,
                    ParamName: paramName,
                    Force: force,
                    Solution: solution,
                    DryRun: dryRun),
                context);
        });

        var command = new Command("change-signature", "Change method signatures.")
        {
            renameParam,
            reorder,
            addParam,
            removeParam
        };

        return command;
    }

    private Task ExecuteAsync(
        ChangeSignatureRequest request,
        RtInvocationContext context)
    {
        return DaemonCommandExecutor.ExecuteAsync(
            _daemon,
            _operation,
            request,
            context);
    }
}
