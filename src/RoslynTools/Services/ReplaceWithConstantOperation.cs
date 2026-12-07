using System.Text.Json.Serialization;
using RoslynTools.Core;

namespace RoslynTools.Services;

internal sealed record ReplaceWithConstantRequest(
    [property: JsonRequired] string Constant,
    string? Solution = null,
    [property: JsonPropertyName("path")] IReadOnlyList<string>? Paths = null,
    [property: JsonPropertyName("exclude")] IReadOnlyList<string>? Excludes = null,
    [property: JsonPropertyName("dry-run")] bool DryRun = true);

/// <summary>
/// What was (or, on a dry run, would be) replaced, site by site, so a person can check that each
/// literal really means the constant before applying; and what was left alone, with the reason.
/// </summary>
internal sealed record ReplaceWithConstantResult(
    string Constant,
    string Value,
    int ReplacedCount,
    IReadOnlyList<ConstantReplacementSite> Replaced,
    IReadOnlyList<ConstantReplacementSkip> Skipped);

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
        var (workspace, solution) = await _sessions.LoadWorkspaceAsync(request.Solution);
        using (workspace)
        {
            try
            {
                var prepared = await _service.PrepareAsync(
                    solution,
                    request.Constant,
                    request.Paths ?? [],
                    request.Excludes ?? [],
                    cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                var value = new ReplaceWithConstantResult(
                    prepared.Constant,
                    prepared.Value,
                    prepared.Replaced.Count,
                    prepared.Replaced,
                    prepared.Skipped);
                if (prepared.Replaced.Count == 0)
                {
                    return Result<MutationExecutionResult<ReplaceWithConstantResult>, RtError>.Ok(
                        MutationExecutionResult<ReplaceWithConstantResult>.NoOp(
                            value,
                            [new MutationDiagnostic(
                                MutationDiagnosticSeverity.Information,
                                $"No literal to replace with {prepared.Constant}.")]));
                }

                var changes = new PreparedChangeSet(solution, prepared.Solution);
                var execution = request.DryRun
                    ? _executor.Preview(value, changes)
                    : await _executor.ApplyAsync(value, changes, cancellationToken: cancellationToken);
                return Result<MutationExecutionResult<ReplaceWithConstantResult>, RtError>.Ok(execution);
            }
            catch (InvalidOperationException exception)
            {
                return Result<MutationExecutionResult<ReplaceWithConstantResult>, RtError>.Err(
                    new RtError(RtErrorKind.InvalidInput, exception.Message));
            }
        }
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
        "Use this instead of manual Edit when an existing const string should replace the literals that repeat its value across the solution or under a path. The dry run lists every site with its line, because the same text does not always mean the same thing: review it, exclude the sites that mean something else with --exclude file:line, then apply.",
        Examples:
        [
            "rt refactor replace-with-constant --constant Sample.WordXml.ParagraphProperties --solution App.slnx",
            "rt refactor rwc --constant Sample.Status.Submitted --path src/Orders --exclude src/Orders/Legacy.cs:42 --solution App.slnx",
            "rt refactor replace-with-constant --constant Sample.Status.Submitted --dry-run false --solution App.slnx"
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
