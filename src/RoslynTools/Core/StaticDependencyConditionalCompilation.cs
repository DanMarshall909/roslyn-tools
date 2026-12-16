using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace RoslynTools.Core;

/// <summary>A place in an original document that prevents a verified conversion.</summary>
internal sealed record StaticDependencyFinding(string Kind, Document Document, int SpanStart, string Message)
{
    internal string Code => $"{Kind}:{Document.FilePath}:{SpanStart}";
}

/// <summary>
/// Finds conditional text that can bind or omit a selected call differently under other preprocessor
/// symbols. A plan is verified in one configuration, but its text is compiled in all of them.
/// </summary>
internal static class StaticDependencyConditionalCompilation
{
    internal const string Kind = "conditional-compilation";

    // The check is textual, because another configuration is not compiled here. It refuses every
    // outermost #if in a document that declares a type the call depends on, and elsewhere conditional
    // text that adds a type with a name the call uses, or a global using. It does not follow the
    // types of the arguments, or other methods that a changed document calls.
    internal static async Task<IReadOnlyList<StaticDependencyFinding>> FindAsync(Project project, INamedTypeSymbol consumer,
        IMethodSymbol source, IMethodSymbol target, ITypeSymbol? receiver, IReadOnlyList<StaticDependencyReference> selected,
        CancellationToken cancellationToken)
    {
        var solution = project.Solution;
        var types = new[] { consumer, source.ContainingType, target.ContainingType, receiver as INamedTypeSymbol }
            .SelectMany(Related).ToHashSet<INamedTypeSymbol>(SymbolEqualityComparer.Default);
        var findings = new List<StaticDependencyFinding>();
        var declaring = new HashSet<DocumentId>();
        foreach (var reference in types.SelectMany(type => type.DeclaringSyntaxReferences))
        {
            if (solution.GetDocument(reference.SyntaxTree) is not { } document || !declaring.Add(document.Id))
                continue;
            var root = (await document.GetSyntaxRootAsync(cancellationToken))!;
            findings.AddRange(Regions(root).Select(region => new StaticDependencyFinding(Kind, document, region.Start,
                "A document that declares the consumer, source or target compiles differently under other preprocessor symbols, which this configuration cannot verify.")));
        }

        var names = types.Select(type => type.Name).Concat(selected.SelectMany(QualifierNames)).ToHashSet(StringComparer.Ordinal);
        var dependencies = solution.GetProjectDependencyGraph().GetProjectsThatThisProjectTransitivelyDependsOn(project.Id);
        foreach (var visible in dependencies.Append(project.Id).Select(id => solution.GetProject(id)!))
        {
            foreach (var document in visible.Documents.Concat(await visible.GetSourceGeneratedDocumentsAsync(cancellationToken)))
            {
                if (declaring.Contains(document.Id) || await document.GetSyntaxRootAsync(cancellationToken) is not { ContainsDirectives: true } root)
                    continue;
                var introduced = IntroducingPositions(root, names, includeGlobalUsings: visible.Id == project.Id).ToArray();
                findings.AddRange(Regions(root).Where(region => introduced.Any(region.Contains))
                    .Select(region => new StaticDependencyFinding(Kind, document, region.Start,
                        "Conditional text declares a type with a name that a selected call uses, or a global using; another configuration can bind the call to something else.")));
            }
        }
        return findings.OrderBy(finding => finding.Code, StringComparer.Ordinal).ToArray();
    }

    // A base type or interface can carry a [Conditional] attribute that an override inherits, and a
    // containing type decides what a nested name means.
    private static IEnumerable<INamedTypeSymbol> Related(INamedTypeSymbol? type)
    {
        for (var outer = type; outer is not null; outer = outer.ContainingType)
        {
            for (var current = outer; current is not null; current = current.BaseType)
                yield return current.OriginalDefinition;
            foreach (var contract in outer.AllInterfaces)
                yield return contract.OriginalDefinition;
        }
    }

    private static IEnumerable<string> QualifierNames(StaticDependencyReference selected) =>
        ((InvocationExpressionSyntax)selected.Reference).Expression is MemberAccessExpressionSyntax access
            ? access.Expression.DescendantNodesAndSelf().OfType<SimpleNameSyntax>().Select(name => name.Identifier.ValueText) : [];

    // Each outermost #if with everything up to its #endif, starting at the directive.
    private static IEnumerable<TextSpan> Regions(SyntaxNode root)
    {
        var depth = 0;
        var start = 0;
        for (var directive = root.ContainsDirectives ? root.GetFirstDirective() : null; directive is not null;
             directive = directive.GetNextDirective())
        {
            if (directive.IsKind(SyntaxKind.IfDirectiveTrivia) && depth++ == 0)
                start = directive.SpanStart;
            else if (directive.IsKind(SyntaxKind.EndIfDirectiveTrivia) && --depth == 0)
                yield return TextSpan.FromBounds(start, directive.SpanStart);
        }
    }

    // Positions of declared type names among the given names, and of global usings, in the text of
    // every branch. Only a type with static members can take over a call that still compiles, so
    // enums and delegates do not count.
    private static IEnumerable<int> IntroducingPositions(SyntaxNode root, HashSet<string> names, bool includeGlobalUsings)
    {
        var previous = "";
        foreach (var (position, token) in AllBranches(root))
        {
            if (previous is "class" or "struct" or "interface" or "record" && names.Contains(token.ValueText)
                || includeGlobalUsings && previous == "global" && token.IsKind(SyntaxKind.UsingKeyword))
                yield return position;
            previous = token.Text;
        }
    }

    // Disabled text is not parsed, so it is lexed here, each stretch on its own: an unfinished
    // literal in one branch then cannot hide the text after it.
    internal static IEnumerable<SyntaxToken> DisabledTokens(SyntaxTrivia disabled) => SyntaxFactory.ParseTokens(disabled.ToString());

    private static IEnumerable<(int Position, SyntaxToken Token)> AllBranches(SyntaxNode root)
    {
        foreach (var token in root.DescendantTokens())
        {
            foreach (var disabled in token.LeadingTrivia.Where(trivia => trivia.IsKind(SyntaxKind.DisabledTextTrivia)))
            {
                foreach (var inactive in DisabledTokens(disabled))
                    yield return (disabled.SpanStart, inactive);
            }
            yield return (token.SpanStart, token);
        }
    }
}
