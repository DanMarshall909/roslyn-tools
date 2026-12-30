using System.Text.Json.Serialization;
using Microsoft.CodeAnalysis;
using RoslynTools.Core;

namespace RoslynTools.Services;

internal sealed record ReplaceWithConstantRequest(
    [property: JsonRequired] string Constant,
    string? Solution = null,
    [property: JsonPropertyName("path")] IReadOnlyList<string>? Paths = null,
    [property: JsonPropertyName("include")] IReadOnlyList<string>? Includes = null,
    [property: JsonPropertyName("exclude")] IReadOnlyList<string>? Excludes = null,
    [property: JsonPropertyName("reviewed")] string? Reviewed = null,
    [property: JsonPropertyName("allow-partial")] bool AllowPartial = false,
    [property: JsonPropertyName("dry-run")] bool DryRun = true);

/// <summary>
/// What was (or, on a dry run, would be) replaced, site by site, so a person can check that each
/// literal really means the constant before applying; and what was left alone, with the reason.
/// Pass <see cref="ReviewToken"/> back with <c>--reviewed</c> to apply.
/// </summary>
internal sealed record ReplaceWithConstantResult(
    string Constant,
    string Value,
    string ReviewToken,
    int ReplacedCount,
    IReadOnlyList<ConstantReplacementSite> Replaced,
    IReadOnlyList<ConstantReplacementSkip> Skipped,
    IReadOnlyList<string> WorkspaceLoadFailures);

internal sealed class ReplaceWithConstantOperation
    : CommandApplicationPort<ReplaceWithConstantRequest,
        MutationExecutionResult<ReplaceWithConstantResult>>, IRtService
{
    private readonly PreparedChangeSetExecutor _executor;
    private readonly IWorkspaceSessionFactory _sessions;
    private readonly ConstantReplacementService _service;

    public ReplaceWithConstantOperation(
        IWorkspaceSessionFactory sessions,
        ConstantReplacementService service,
        ISolutionChangeWriter writer)
    {
        _sessions = sessions;
        _service = service;
        _executor = new PreparedChangeSetExecutor(new SolutionPreparedChangeSetWriter(writer));
    }

    public override ApplicationCommandDefinition Definition => ReplaceWithConstantCommandDefinition.Definition;

    public override async Task<Result<MutationExecutionResult<ReplaceWithConstantResult>, RtError>> ExecuteAsync(
        ReplaceWithConstantRequest request,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!request.DryRun && string.IsNullOrWhiteSpace(request.Reviewed))
        {
            return Invalid(
                "Applying needs --reviewed with the review token from a dry run, so that what is applied is what was reviewed.");
        }

        var (workspace, solution) = await _sessions.LoadWorkspaceAsync(request.Solution);
        using (workspace)
        {
            try
            {
                var prepared = await _service.PrepareAsync(
                    solution,
                    request.Constant,
                    new ConstantReplacementScope(request.Paths ?? [], request.Includes ?? [], request.Excludes ?? []),
                    cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();

                var auditWarnings = WorkspaceDiagnosticRegistry.GetAuditWarnings(workspace)
                    .Select(warning => new MutationDiagnostic(
                        MutationDiagnosticSeverity.Warning,
                        warning.Message,
                        warning.Id,
                        new Dictionary<string, string> { ["projectPath"] = warning.ProjectPath! }));
                var loadFailures = await LoadFailuresAsync(workspace, solution, cancellationToken);
                if (!request.DryRun && !string.Equals(request.Reviewed, prepared.ReviewToken, StringComparison.OrdinalIgnoreCase))
                {
                    // The token this apply would need is left out: it would let the apply go ahead
                    // without anyone reading the dry run it stands for.
                    return Invalid(
                        $"This apply is not what was reviewed with token {request.Reviewed}: the candidates changed since, or --constant, --path, --include or --exclude differ from that dry run. Run the dry run again with the options you mean to apply, review it, and apply with its token.");
                }

                if (!request.DryRun && loadFailures.Count > 0 && !request.AllowPartial)
                {
                    return Invalid(
                        "Part of the workspace did not load, so literals in it were not searched: "
                        + string.Join(" | ", loadFailures)
                        + ". Fix the load, or pass --allow-partial to apply to what loaded.");
                }

                var value = new ReplaceWithConstantResult(
                    prepared.Constant,
                    prepared.Value,
                    prepared.ReviewToken,
                    prepared.Replaced.Count,
                    prepared.Replaced,
                    prepared.Skipped,
                    loadFailures);
                if (prepared.Replaced.Count == 0)
                {
                    return Result<MutationExecutionResult<ReplaceWithConstantResult>, RtError>.Ok(
                        MutationExecutionResult<ReplaceWithConstantResult>.NoOp(
                            value,
                            [new MutationDiagnostic(
                                MutationDiagnosticSeverity.Information,
                                $"No literal to replace with {prepared.Constant}."), .. auditWarnings]));
                }

                var changes = new PreparedChangeSet(solution, prepared.Solution);
                var execution = request.DryRun
                    ? _executor.Preview(value, changes)
                    : await _executor.ApplyAsync(value, changes, cancellationToken: cancellationToken);
                return Result<MutationExecutionResult<ReplaceWithConstantResult>, RtError>.Ok(new(
                    execution.Status,
                    execution.Value,
                    execution.AffectedPaths,
                    [.. execution.Diagnostics, .. auditWarnings]));
            }
            catch (InvalidOperationException exception)
            {
                return Invalid(exception.Message);
            }
        }
    }

    private static Result<MutationExecutionResult<ReplaceWithConstantResult>, RtError> Invalid(string message) =>
        Result<MutationExecutionResult<ReplaceWithConstantResult>, RtError>.Err(new RtError(RtErrorKind.InvalidInput, message));

    /// <summary>Projects that failed to load or compile: their files were not searched.</summary>
    private static async Task<IReadOnlyList<string>> LoadFailuresAsync(
        Workspace workspace,
        Solution solution,
        CancellationToken cancellationToken)
    {
        var failures = WorkspaceDiagnosticRegistry.Get(workspace)
            .Where(d => d.Kind == WorkspaceDiagnosticKind.Failure)
            .Select(d => d.Message)
            .ToList();
        foreach (var project in solution.Projects)
        {
            if (await project.GetCompilationAsync(cancellationToken) is null)
            {
                failures.Add($"{project.Name} did not produce a compilation");
            }
        }

        return failures;
    }
}

internal static class ReplaceWithConstantCommandDefinition
{
    internal static RtCommandInfo Info { get; } = new(
        "replace-with-constant",
        true,
        false,
        "refactor",
        Aliases: ["rwc"],
        WhenToUse:
        "Use this instead of manual Edit when an existing const string should replace the literals that repeat its value across the solution or under a path. The same text does not always mean the same thing, so the dry run lists every candidate with an id and a review token: review it, keep the right ones with --include or drop the wrong ones with --exclude (ids, or a file or folder), then run the dry run once more with those choices and apply the same command with --reviewed <token>. Apply refuses if the candidates or the choices changed since the review.",
        Examples:
        [
            "rt refactor replace-with-constant --constant Sample.WordXml.ParagraphProperties --solution App.slnx",
            "rt refactor rwc --constant Sample.Status.Submitted --path src/Orders --exclude \"src/Orders/Legacy.cs:Legacy.Read#1\" --solution App.slnx",
            "rt refactor rwc --constant Sample.Status.Submitted --path src/Orders --exclude \"src/Orders/Legacy.cs:Legacy.Read#1\" --reviewed 3f9c0a1b2c3d4e5f --dry-run false --solution App.slnx"
        ]);

    internal static ApplicationCommandDefinition Definition { get; } = new(
        Info,
        typeof(ReplaceWithConstantRequest),
        typeof(MutationExecutionResult<ReplaceWithConstantResult>),
        true,
        CommandSafety.ReviewByDefault,
        CommandExecutionPlacement.InProcess,
        []);
}
