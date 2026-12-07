using System.Diagnostics.CodeAnalysis;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Editing;
using Microsoft.CodeAnalysis.Formatting;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Simplification;
using RoslynTools.Core;

namespace RoslynTools.Services;

/// <summary>A string literal that reads the constant's value, as the review lists it.</summary>
internal sealed record ConstantReplacementSite(
    string File,
    int Line,
    string? TypeName,
    string? MemberName,
    string Text);

/// <summary>A literal with the constant's value that the command leaves alone, and why.</summary>
internal sealed record ConstantReplacementSkip(
    string File,
    int Line,
    string Reason);

internal sealed record PreparedConstantReplacement(
    Solution Solution,
    string Constant,
    string Value,
    IReadOnlyList<ConstantReplacementSite> Replaced,
    IReadOnlyList<ConstantReplacementSkip> Skipped);

/// <summary>
/// Replaces string literals across a solution with an existing <c>const string</c> of the same value.
/// A literal with the same text does not always mean the same thing, so every site is reported for
/// review and any of them can be excluded by file and line.
/// </summary>
[SuppressMessage("Performance", "CA1822:Mark members as static",
    Justification = "Resolved from dependency injection like the other IRtService services.")]
internal sealed class ConstantReplacementService : IRtService
{
    internal const string ExcludedReason = "excluded";
    internal const string ConstDeclarationReason = "inside a const string declaration";
    internal const string InaccessibleReason = "the constant is not accessible here";

    internal async Task<PreparedConstantReplacement> PrepareAsync(
        Solution solution,
        string constant,
        IReadOnlyList<string> paths,
        IReadOnlyList<string> excludes,
        CancellationToken cancellationToken = default)
    {
        var (field, owner) = await FindConstantAsync(solution, constant, cancellationToken);
        var value = (string)field.ConstantValue!;
        var fieldId = field.GetDocumentationCommentId()!;
        var qualifiedName = field.ContainingType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat) + "." + field.Name;
        var exclusions = excludes.Select(SiteFilter.Parse).ToList();
        var rtIgnore = RtIgnore.ForSolution(solution);

        var replaced = new List<ConstantReplacementSite>();
        var skipped = new List<ConstantReplacementSkip>();
        var dependents = solution.GetProjectDependencyGraph()
            .GetProjectsThatTransitivelyDependOnThisProject(owner.Id)
            .Append(owner.Id)
            .ToHashSet();
        var updated = solution;

        foreach (var project in solution.Projects.Where(p => dependents.Contains(p.Id) && p.Language == LanguageNames.CSharp))
        {
            foreach (var document in project.Documents)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var path = document.FilePath ?? document.Name;
                if (FilePathFilters.IsGeneratedOrIntermediate(document.FilePath)
                    || rtIgnore.IsIgnored(document.FilePath, "replace-with-constant")
                    || (paths.Count > 0 && !paths.Any(p => SiteFilter.IsUnder(path, p))))
                {
                    continue;
                }

                var root = await document.GetSyntaxRootAsync(cancellationToken);
                if (root is null)
                {
                    continue;
                }

                var literals = root.DescendantNodes()
                    .OfType<LiteralExpressionSyntax>()
                    .Where(l => l.IsKind(SyntaxKind.StringLiteralExpression) && l.Token.ValueText == value)
                    .ToList();
                if (literals.Count == 0)
                {
                    continue;
                }

                var model = await document.GetSemanticModelAsync(cancellationToken)
                    ?? throw new InvalidOperationException($"Cannot read the semantic model for '{path}'.");
                var resolved = DocumentationCommentId.GetFirstSymbolForDeclarationId(fieldId, model.Compilation);
                var targets = new List<LiteralExpressionSyntax>();

                foreach (var literal in literals)
                {
                    if (IsDeclarationOf(field, literal))
                    {
                        continue;
                    }

                    var line = literal.GetLocation().GetLineSpan().StartLinePosition.Line + 1;
                    var reason = exclusions.Any(e => e.Matches(path, line)) ? ExcludedReason
                        : IsInConstStringDeclaration(literal) ? ConstDeclarationReason
                        : resolved is null || !model.IsAccessible(literal.SpanStart, resolved) ? InaccessibleReason
                        : null;

                    if (reason is not null)
                    {
                        skipped.Add(new ConstantReplacementSkip(path, line, reason));
                        continue;
                    }

                    targets.Add(literal);
                    replaced.Add(new ConstantReplacementSite(
                        path,
                        line,
                        literal.Ancestors().OfType<BaseTypeDeclarationSyntax>().FirstOrDefault()?.Identifier.Text,
                        MemberName(literal),
                        LineText(literal)));
                }

                if (targets.Count == 0)
                {
                    continue;
                }

                var rewritten = root.ReplaceNodes(
                    targets,
                    (original, _) => SyntaxFactory.ParseExpression(qualifiedName)
                        .WithTriviaFrom(original)
                        .WithAdditionalAnnotations(Simplifier.Annotation, Simplifier.AddImportsAnnotation));
                var withImports = await ImportAdder.AddImportsAsync(
                    document.WithSyntaxRoot(rewritten),
                    Simplifier.AddImportsAnnotation,
                    cancellationToken: cancellationToken);
                var reduced = await Simplifier.ReduceAsync(withImports, cancellationToken: cancellationToken);
                var formatted = await Formatter.FormatAsync(reduced, Formatter.Annotation, cancellationToken: cancellationToken);
                updated = updated.WithDocumentSyntaxRoot(
                    document.Id,
                    (await formatted.GetSyntaxRootAsync(cancellationToken))!);
            }
        }

        return new PreparedConstantReplacement(
            updated,
            field.ContainingType.ToDisplayString() + "." + field.Name,
            value,
            replaced,
            skipped);
    }

    private static async Task<(IFieldSymbol Field, Project Owner)> FindConstantAsync(
        Solution solution,
        string constant,
        CancellationToken cancellationToken)
    {
        var name = constant[(constant.LastIndexOf('.') + 1)..];
        var matches = new Dictionary<string, (IFieldSymbol Field, Project Owner)>(StringComparer.Ordinal);

        foreach (var project in solution.Projects.Where(p => p.Language == LanguageNames.CSharp))
        {
            var compilation = await project.GetCompilationAsync(cancellationToken);
            if (compilation is null)
            {
                continue;
            }

            foreach (var field in compilation.GetSymbolsWithName(name, SymbolFilter.Member, cancellationToken).OfType<IFieldSymbol>())
            {
                var full = field.ContainingType.ToDisplayString() + "." + field.Name;
                if (field.Locations.Any(l => l.IsInSource)
                    && (full == constant || full.EndsWith("." + constant, StringComparison.Ordinal)))
                {
                    matches.TryAdd(field.GetDocumentationCommentId()!, (field, project));
                }
            }
        }

        if (matches.Count == 0)
        {
            throw new InvalidOperationException($"No field named '{constant}' was found in the solution.");
        }

        if (matches.Count > 1)
        {
            throw new InvalidOperationException(
                $"'{constant}' names more than one field: "
                + string.Join(", ", matches.Values.Select(m => m.Field.ContainingType.ToDisplayString() + "." + m.Field.Name))
                + ". Give the fully qualified name.");
        }

        var (found, owner) = matches.Values.Single();
        if (!found.IsConst || found.Type.SpecialType != SpecialType.System_String || found.ConstantValue is not string)
        {
            throw new InvalidOperationException($"'{constant}' is not a const string.");
        }

        return (found, owner);
    }

    private static bool IsDeclarationOf(IFieldSymbol field, SyntaxNode literal) =>
        field.DeclaringSyntaxReferences.Any(r =>
            r.SyntaxTree.FilePath == literal.SyntaxTree.FilePath && r.Span.Contains(literal.Span));

    private static bool IsInConstStringDeclaration(SyntaxNode node) =>
        node.Ancestors().Any(a =>
            (a is FieldDeclarationSyntax field && field.Modifiers.Any(SyntaxKind.ConstKeyword))
            || (a is LocalDeclarationStatementSyntax local && local.IsConst));

    private static string LineText(SyntaxNode node)
    {
        var text = node.SyntaxTree.GetText();
        var line = text.Lines.GetLineFromPosition(node.SpanStart);
        return line.ToString().Trim();
    }

    private static string? MemberName(SyntaxNode node)
    {
        foreach (var ancestor in node.Ancestors())
        {
            switch (ancestor)
            {
                case MethodDeclarationSyntax method:
                    return method.Identifier.Text;
                case ConstructorDeclarationSyntax constructor:
                    return constructor.Identifier.Text;
                case PropertyDeclarationSyntax property:
                    return property.Identifier.Text;
                case FieldDeclarationSyntax field:
                    return string.Join(", ", field.Declaration.Variables.Select(v => v.Identifier.Text));
            }
        }

        return null;
    }

    /// <summary>A <c>file:line</c> or path filter. A relative path matches the end of a document's path.</summary>
    private sealed record SiteFilter(string Path, int? Line)
    {
        public static SiteFilter Parse(string text)
        {
            var colon = text.LastIndexOf(':');
            return colon > 1 && int.TryParse(text[(colon + 1)..], out var line)
                ? new SiteFilter(text[..colon], line)
                : new SiteFilter(text, null);
        }

        public bool Matches(string file, int line) => (Line is null || Line == line) && IsUnder(file, Path);

        public static bool IsUnder(string file, string path)
        {
            var normalizedFile = Normalize(file);
            var normalizedPath = Normalize(path).TrimEnd('/');
            return System.IO.Path.IsPathRooted(path)
                ? normalizedFile.Equals(normalizedPath, StringComparison.OrdinalIgnoreCase)
                  || normalizedFile.StartsWith(normalizedPath + "/", StringComparison.OrdinalIgnoreCase)
                : normalizedFile.EndsWith("/" + normalizedPath, StringComparison.OrdinalIgnoreCase)
                  || normalizedFile.Contains("/" + normalizedPath + "/", StringComparison.OrdinalIgnoreCase);
        }

        private static string Normalize(string path) => path.Replace('\\', '/');
    }
}
