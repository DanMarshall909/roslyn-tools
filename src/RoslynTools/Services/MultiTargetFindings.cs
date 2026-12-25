using Microsoft.CodeAnalysis;

namespace RoslynTools.Services;

/// <summary>
/// Combines what each project says about the same source declaration. A multi-targeted project, or a
/// file linked into several projects, declares one symbol per project from a single piece of text.
/// Deleting that text removes all of them, so the declaration is unused only where every project agrees.
/// </summary>
internal sealed class MultiTargetFindings
{
    private readonly HashSet<SourceDeclaration> _live = [];

    private readonly List<(IReadOnlyList<SourceDeclaration> Declarations, UnusedSymbol Finding)> _unused = [];

    internal void MarkLive(ISymbol symbol) => _live.UnionWith(DeclarationsOf(symbol));

    internal void AddUnused(ISymbol symbol, UnusedSymbol finding) => _unused.Add((DeclarationsOf(symbol), finding));

    /// <summary>
    /// One finding per unused declaration, in discovery order, keeping the least confident answer where
    /// the projects differ.
    /// </summary>
    internal List<UnusedSymbol> ToList() =>
        _unused
            .Where(entry => !entry.Declarations.Any(_live.Contains))
            .Select(entry => entry.Finding)
            .GroupBy(finding => (finding.Kind, finding.Name, finding.FilePath, finding.Line))
            .SelectMany(group => group.Key.FilePath is null
                ? group.AsEnumerable()
                : [group.FirstOrDefault(finding => finding.Confidence == UnusedConfidence.Low) ?? group.First()])
            .ToList();

    /// <summary>By the declared name's position, because an attribute only one target has moves the declaration's start.</summary>
    private static List<SourceDeclaration> DeclarationsOf(ISymbol symbol) =>
        symbol.Locations
            .Where(location => location.SourceTree is { FilePath.Length: > 0 })
            .Select(location => new SourceDeclaration(location.SourceTree!.FilePath, location.SourceSpan.Start))
            .ToList();

    private readonly record struct SourceDeclaration(string FilePath, int Start);
}
