using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using Microsoft.CodeAnalysis;

namespace RoslynTools.Core;

/// <summary>Retains workspace events throughout acquisition and deferred compilation, independently of text rendering.</summary>
internal static class WorkspaceDiagnosticRegistry
{
    private static readonly ConditionalWeakTable<Workspace, Entry> Entries = new();

    internal static void Capture(Workspace workspace)
    {
        var entry = Entries.GetValue(workspace, _ => new Entry());
        lock (entry)
        {
            if (entry.Registered)
                return;
            workspace.RegisterWorkspaceFailedHandler(arguments => Record(workspace, arguments.Diagnostic));
            entry.Registered = true;
        }
    }

    /// <summary>
    ///     Says which warnings are about vulnerable packages. They are kept as warnings that do not affect
    ///     completeness. Call it before the solution is opened, because each event is judged on arrival.
    /// </summary>
    internal static void UseAudit(Workspace workspace, NuGetAudit audit)
    {
        var entry = Entries.GetValue(workspace, _ => new Entry());
        lock (entry)
            entry.Audit = audit;
    }

    internal static void Record(Workspace workspace, WorkspaceDiagnostic diagnostic)
    {
        var entry = Entries.GetValue(workspace, _ => new Entry());
        lock (entry)
        {
            if (entry.Audit?.Find(diagnostic) is { } audit)
            {
                entry.Original.Add(new WorkspaceDiagnostic(WorkspaceDiagnosticKind.Warning, diagnostic.Message));
                entry.Structured.Add(new WorkspaceAcquisitionDiagnostic(
                    audit.Code, DiagnosticSeverity.Warning, CompletenessDiagnosticImpact.None,
                    NuGetAudit.Origin, audit.Message, ProjectPath: audit.ProjectPath));
                return;
            }

            entry.Original.Add(diagnostic);
            entry.Structured.Add(new WorkspaceAcquisitionDiagnostic(
                $"workspace.{entry.Structured.Count + 1}",
                diagnostic.Kind == WorkspaceDiagnosticKind.Failure ? DiagnosticSeverity.Error : DiagnosticSeverity.Warning,
                diagnostic.Kind == WorkspaceDiagnosticKind.Failure
                    ? CompletenessDiagnosticImpact.RequiredInputIncomplete
                    : CompletenessDiagnosticImpact.Unknown,
                "workspace", diagnostic.Message));
        }
    }

    internal static void Record(Workspace workspace, WorkspaceAcquisitionDiagnostic diagnostic)
    {
        var entry = Entries.GetValue(workspace, _ => new Entry());
        lock (entry)
            entry.Structured.Add(diagnostic);
    }

    /// <summary>True for a load failure as Roslyn reports it, unless it is a warning about a vulnerable package.</summary>
    internal static bool IsLoadFailure(Workspace workspace, WorkspaceDiagnostic diagnostic)
    {
        if (diagnostic.Kind != WorkspaceDiagnosticKind.Failure)
            return false;
        if (!Entries.TryGetValue(workspace, out var entry))
            return true;
        lock (entry)
            return entry.Audit?.Find(diagnostic) is null;
    }

    internal static IReadOnlyList<WorkspaceDiagnostic> Get(Workspace workspace)
    {
        if (!Entries.TryGetValue(workspace, out var entry))
            return [];
        lock (entry)
            return entry.Original.ToImmutableArray();
    }

    /// <summary>The warnings about vulnerable packages, once for each package and project.</summary>
    internal static IEnumerable<WorkspaceAcquisitionDiagnostic> GetAuditWarnings(Workspace workspace) =>
        GetStructured(workspace).Where(diagnostic => diagnostic.Origin == NuGetAudit.Origin).Distinct();

    internal static ImmutableArray<WorkspaceAcquisitionDiagnostic> GetStructured(Workspace workspace)
    {
        if (!Entries.TryGetValue(workspace, out var entry))
            return [];
        lock (entry)
            return entry.Structured.ToImmutableArray();
    }

    private sealed class Entry
    {
        internal bool Registered { get; set; }
        internal NuGetAudit? Audit { get; set; }
        internal List<WorkspaceDiagnostic> Original { get; } = [];
        internal List<WorkspaceAcquisitionDiagnostic> Structured { get; } = [];
    }
}
