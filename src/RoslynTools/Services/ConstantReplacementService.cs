using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Editing;
using Microsoft.CodeAnalysis.Formatting;
using Microsoft.CodeAnalysis.Simplification;
using RoslynTools.Core;

namespace RoslynTools.Services;

/// <summary>A string literal that reads the constant's value and is replaced, as the review lists it.</summary>
/// <param name="Id">Stable across line moves: the file, the member and the literal's place among the
/// member's literals of this value. Pass it to <c>--include</c> or <c>--exclude</c>.</param>
/// <param name="FullyQualified">True when adding a <c>using</c> would have broken the file, so the site
/// names the constant in full instead.</param>
internal sealed record ConstantReplacementSite(
    string Id,
    string File,
    int Line,
    string? TypeName,
    string? MemberName,
    string Text,
    bool FullyQualified = false);

/// <summary>A literal with the constant's value that the command leaves alone, and why.</summary>
internal sealed record ConstantReplacementSkip(
    string Id,
    string File,
    int Line,
    string Reason,
    string Text);

internal sealed record PreparedConstantReplacement(
    Solution Solution,
    string Constant,
    string Value,
    string ReviewToken,
    IReadOnlyList<ConstantReplacementSite> Replaced,
    IReadOnlyList<ConstantReplacementSkip> Skipped);

/// <summary>What to replace: the paths to search, and the reviewer's choices among the candidates.</summary>
internal sealed record ConstantReplacementScope(
    IReadOnlyList<string> Paths,
    IReadOnlyList<string> Includes,
    IReadOnlyList<string> Excludes);

/// <summary>
/// Replaces string literals across a solution with an existing <c>const string</c> of the same value.
/// A literal with the same text does not always mean the same thing, so every candidate is listed with a
/// stable id for review, and the reviewer includes or excludes candidates by id. The review token is a
/// hash of the candidates and of which ones are replaced, so an apply can refuse when the candidates or
/// the choices changed after the review.
/// </summary>
[SuppressMessage("Performance", "CA1822:Mark members as static",
    Justification = "Resolved from dependency injection like the other IRtService services.")]
internal sealed class ConstantReplacementService : IRtService
{
    internal const string ExcludedReason = "excluded";
    internal const string NotIncludedReason = "not included";
    internal const string ConstDeclarationReason = "inside a const string declaration";
    internal const string StaticReadonlyReason = "initializes a static readonly field";
    internal const string InterpolatedReason = "part of an interpolated string";
    internal const string InaccessibleReason = "the constant is not accessible here";
    internal const string UnreferencedProjectReason = "the file is also compiled by a project that cannot see the constant";
    internal const string DoesNotCompileReason = "the replacement does not compile here";

    private const string CommandName = "replace-with-constant";
    private const int ReviewTokenLength = 16;
    private const char IdOrdinalSeparator = '#';

    internal async Task<PreparedConstantReplacement> PrepareAsync(
        Solution solution,
        string constant,
        ConstantReplacementScope scope,
        CancellationToken cancellationToken = default)
    {
        var (field, owners) = await FindConstantAsync(solution, constant, cancellationToken);
        var value = (string)field.ConstantValue!;
        var fieldId = field.GetDocumentationCommentId()!;
        var displayName = field.ContainingType.ToDisplayString() + "." + field.Name;
        var qualifiedName = field.ContainingType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat) + "." + field.Name;
        var rtIgnore = RtIgnore.ForSolution(solution);
        var solutionDirectory = Path.GetDirectoryName(solution.FilePath);

        // A project built for several frameworks loads as one project per framework, each declaring
        // the constant. All of them, and everything that references any of them, can see it.
        var graph = solution.GetProjectDependencyGraph();
        var dependents = owners
            .SelectMany(o => graph.GetProjectsThatTransitivelyDependOnThisProject(o.Id).Append(o.Id))
            .ToHashSet();

        var files = solution.Projects
            .Where(p => p.Language == LanguageNames.CSharp)
            .SelectMany(p => p.Documents)
            .Where(d => d.FilePath is not null)
            .GroupBy(d => d.FilePath!, PathComparer)
            .Where(g => g.Any(d => dependents.Contains(d.Project.Id)));

        var candidates = new List<Candidate>();
        foreach (var file in files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var path = file.Key;
            if (FilePathFilters.IsGeneratedOrIntermediate(path)
                || rtIgnore.IsIgnored(path, CommandName)
                || (scope.Paths.Count > 0 && !scope.Paths.Any(p => PathFilter.IsUnder(path, p))))
            {
                continue;
            }

            var document = file.First(d => dependents.Contains(d.Project.Id));
            var root = await document.GetSyntaxRootAsync(cancellationToken);
            if (root is null)
            {
                continue;
            }

            var found = FindLiterals(root, value).Where(n => !IsDeclarationOf(field, n)).ToList();
            if (found.Count == 0)
            {
                continue;
            }

            var model = await document.GetSemanticModelAsync(cancellationToken)
                ?? throw new InvalidOperationException($"Cannot read the semantic model for '{path}'.");
            var resolved = DocumentationCommentId.GetFirstSymbolForDeclarationId(fieldId, model.Compilation);
            var sharedWithOthers = file.Any(d => !dependents.Contains(d.Project.Id));
            var displayPath = DisplayPath(path, solutionDirectory);
            var ordinals = new Dictionary<string, int>(StringComparer.Ordinal);

            foreach (var node in found)
            {
                var typeName = node.Ancestors().OfType<BaseTypeDeclarationSyntax>().FirstOrDefault()?.Identifier.Text;
                var memberName = MemberName(node);
                var memberKey = string.Join('.', new[] { typeName, memberName }.Where(n => n is not null));
                var ordinal = ordinals[memberKey] = ordinals.GetValueOrDefault(memberKey) + 1;
                var rule = node is InterpolatedStringTextSyntax ? InterpolatedReason
                    : IsInConstStringDeclaration(node) ? ConstDeclarationReason
                    : IsInStaticReadonlyInitializer(node) ? StaticReadonlyReason
                    : resolved is null || !model.IsAccessible(node.SpanStart, resolved) ? InaccessibleReason
                    : sharedWithOthers ? UnreferencedProjectReason
                    : null;

                candidates.Add(new Candidate(
                    $"{displayPath}:{(memberKey.Length == 0 ? "<file>" : memberKey)}{IdOrdinalSeparator}{ordinal}",
                    path,
                    document,
                    node,
                    typeName,
                    memberName,
                    node.GetLocation().GetLineSpan().StartLinePosition.Line + 1,
                    LineText(node),
                    rule));
            }
        }

        var chosen = Choose(candidates, scope);
        var replaced = new List<ConstantReplacementSite>();
        var skipped = chosen.Where(c => c.Reason is not null).Select(c => c.Candidate.ToSkip(c.Reason!)).ToList();
        var updated = solution;

        foreach (var group in chosen.Where(c => c.Reason is null).Select(c => c.Candidate).GroupBy(c => c.Path, PathComparer))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var targets = group.ToList();
            var document = targets[0].Document;
            var sameFile = solution.Projects.SelectMany(p => p.Documents)
                .Where(d => PathComparer.Equals(d.FilePath, group.Key))
                .ToList();

            var rewrite = await RewriteAsync(document, sameFile, targets, qualifiedName, addImports: true, cancellationToken);
            var fullyQualified = false;
            if (rewrite is null)
            {
                rewrite = await RewriteAsync(document, sameFile, targets, qualifiedName, addImports: false, cancellationToken);
                fullyQualified = true;
            }

            if (rewrite is null)
            {
                skipped.AddRange(targets.Select(t => t.ToSkip(DoesNotCompileReason)));
                continue;
            }

            // One file on disk: change it through one document, or the change set sees the path twice.
            updated = updated.WithDocumentText(document.Id, rewrite);
            replaced.AddRange(targets.Select(t => t.ToSite(fullyQualified)));
        }

        return new PreparedConstantReplacement(
            updated,
            displayName,
            value,
            ReviewToken(displayName, value, candidates, replaced),
            replaced,
            skipped.OrderBy(s => s.File, StringComparer.Ordinal).ThenBy(s => s.Line).ToList());
    }

    private static StringComparer PathComparer =>
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    /// <summary>
    /// The new text of one file with its literals replaced, or <see langword="null"/> when the edit adds a
    /// compiler error in any project that compiles the file. Adding a <c>using</c> can make a name elsewhere
    /// in the file ambiguous, so the caller retries without imports, naming the constant in full.
    /// </summary>
    private static async Task<Microsoft.CodeAnalysis.Text.SourceText?> RewriteAsync(
        Document document,
        IReadOnlyList<Document> sameFile,
        IReadOnlyList<Candidate> targets,
        string qualifiedName,
        bool addImports,
        CancellationToken cancellationToken)
    {
        var root = (await document.GetSyntaxRootAsync(cancellationToken))!;
        var nodes = targets.Select(t => t.Node).ToHashSet();
        var rewritten = root.ReplaceNodes(
            nodes,
            (original, _) => SyntaxFactory.ParseExpression(qualifiedName)
                .WithTriviaFrom(original)
                .WithAdditionalAnnotations(addImports
                    ? [Simplifier.Annotation, Simplifier.AddImportsAnnotation]
                    : [Simplifier.Annotation]));
        var edited = document.WithSyntaxRoot(rewritten);
        if (addImports)
        {
            edited = await ImportAdder.AddImportsAsync(edited, Simplifier.AddImportsAnnotation, cancellationToken: cancellationToken);
        }

        var reduced = await Simplifier.ReduceAsync(edited, cancellationToken: cancellationToken);
        var formatted = await Formatter.FormatAsync(reduced, Formatter.Annotation, cancellationToken: cancellationToken);
        var text = await formatted.GetTextAsync(cancellationToken);

        foreach (var sibling in sameFile)
        {
            var before = await ErrorsAsync(sibling, cancellationToken);
            var after = await ErrorsAsync(sibling.WithText(text), cancellationToken);
            foreach (var (key, count) in after)
            {
                if (count > before.GetValueOrDefault(key))
                {
                    return null;
                }
            }
        }

        return text;
    }

    private static async Task<Dictionary<string, int>> ErrorsAsync(Document document, CancellationToken cancellationToken)
    {
        var model = await document.GetSemanticModelAsync(cancellationToken);
        return (model?.GetDiagnostics(cancellationToken: cancellationToken) ?? [])
            .Where(d => d.Severity == DiagnosticSeverity.Error)
            .GroupBy(d => d.Id + " " + d.GetMessage(System.Globalization.CultureInfo.InvariantCulture), StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);
    }

    private static List<(Candidate Candidate, string? Reason)> Choose(
        IReadOnlyList<Candidate> candidates,
        ConstantReplacementScope scope)
    {
        var lines = scope.Excludes.Where(IsFileAndLine).ToList();
        if (lines.Count > 0)
        {
            throw new InvalidOperationException(
                "--exclude takes a candidate id from a dry run, or a file or folder, not a line number: "
                + string.Join(", ", lines.Select(l => $"'{l}'")) + ".");
        }

        var ids = candidates.Select(c => c.Id).ToHashSet(StringComparer.Ordinal);
        var unknown = scope.Includes.Concat(scope.Excludes.Where(IsCandidateId))
            .Where(id => !ids.Contains(id))
            .ToList();
        if (unknown.Count > 0)
        {
            throw new InvalidOperationException(
                "No candidate has the id " + string.Join(", ", unknown.Select(id => $"'{id}'"))
                + ". Take the ids from a dry run of the same command.");
        }

        var includes = scope.Includes.ToHashSet(StringComparer.Ordinal);
        var excludedIds = scope.Excludes.Where(IsCandidateId).ToHashSet(StringComparer.Ordinal);
        var excludedPaths = scope.Excludes.Where(e => !IsCandidateId(e)).ToList();

        return candidates
            .Select(c => (c, c.Rule
                ?? (excludedIds.Contains(c.Id) || excludedPaths.Any(p => PathFilter.IsUnder(c.Path, p)) ? ExcludedReason
                    : includes.Count > 0 && !includes.Contains(c.Id) ? NotIncludedReason
                    : null)))
            .ToList();
    }

    private static bool IsCandidateId(string text) => text.Contains(IdOrdinalSeparator, StringComparison.Ordinal);

    /// <summary>The earlier <c>file:line</c> form. Read as a path it would match nothing and exclude nothing.</summary>
    private static bool IsFileAndLine(string text)
    {
        var colon = text.LastIndexOf(':');
        return colon > 0
            && colon < text.Length - 1
            && !IsCandidateId(text)
            && text.AsSpan(colon + 1).IndexOfAnyExceptInRange('0', '9') < 0;
    }

    /// <summary>
    /// A short hash of every candidate's id and line text, and of what is done with it: replaced by the
    /// short name, replaced by the full name, or left. It changes when a candidate's line changes, when
    /// a candidate appears or goes, and when the choices do, so an apply writes the literals the dry run
    /// listed and no others. Why a literal is left alone is not hashed: an include list and an exclude
    /// list that pick the same replacements among the same candidates give the same token.
    /// </summary>
    private static string ReviewToken(
        string constant,
        string value,
        IEnumerable<Candidate> candidates,
        IEnumerable<ConstantReplacementSite> replaced)
    {
        var outcomes = replaced.ToDictionary(
            r => r.Id,
            r => r.FullyQualified ? "replace in full" : "replace",
            StringComparer.Ordinal);
        var builder = new StringBuilder().Append(constant).Append('\n').Append(value).Append('\n');
        foreach (var candidate in candidates.OrderBy(c => c.Id, StringComparer.Ordinal))
        {
            builder.Append(candidate.Id).Append('\t')
                .Append(outcomes.GetValueOrDefault(candidate.Id, "leave")).Append('\t')
                .Append(candidate.Text).Append('\n');
        }

        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(builder.ToString())))[..ReviewTokenLength]
            .ToLowerInvariant();
    }

    private static IEnumerable<SyntaxNode> FindLiterals(SyntaxNode root, string value) =>
        root.DescendantNodes().Where(n => n switch
        {
            LiteralExpressionSyntax literal => literal.IsKind(SyntaxKind.StringLiteralExpression) && literal.Token.ValueText == value,
            InterpolatedStringTextSyntax text => text.TextToken.ValueText == value,
            _ => false
        });

    private static string DisplayPath(string path, string? solutionDirectory)
    {
        if (solutionDirectory is not null)
        {
            var relative = Path.GetRelativePath(solutionDirectory, path);
            if (!relative.StartsWith("..", StringComparison.Ordinal) && !Path.IsPathRooted(relative))
            {
                path = relative;
            }
        }

        return path.Replace('\\', '/');
    }

    /// <summary>
    /// The constant, and every project that declares it: one per target framework for a project built
    /// for several, and each project that compiles a shared source file.
    /// </summary>
    private static async Task<(IFieldSymbol Field, IReadOnlyList<Project> Owners)> FindConstantAsync(
        Solution solution,
        string constant,
        CancellationToken cancellationToken)
    {
        var name = constant[(constant.LastIndexOf('.') + 1)..];
        var matches = new Dictionary<string, List<(IFieldSymbol Field, Project Owner)>>(StringComparer.Ordinal);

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
                    var id = field.GetDocumentationCommentId()!;
                    if (!matches.TryGetValue(id, out var declared))
                    {
                        matches[id] = declared = [];
                    }

                    declared.Add((field, project));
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
                + string.Join(", ", matches.Values.Select(m => m[0].Field.ContainingType.ToDisplayString() + "." + m[0].Field.Name))
                + ". Give the fully qualified name.");
        }

        var declarations = matches.Values.Single();
        if (declarations.Any(d => !d.Field.IsConst
                || d.Field.Type.SpecialType != SpecialType.System_String
                || d.Field.ConstantValue is not string))
        {
            throw new InvalidOperationException($"'{constant}' is not a const string.");
        }

        var found = declarations[0].Field;
        var value = (string)found.ConstantValue!;
        if (declarations.Any(d => (string)d.Field.ConstantValue! != value))
        {
            throw new InvalidOperationException(
                $"'{constant}' does not have the same value in every project that declares it ("
                + string.Join(", ", declarations.Select(d => d.Owner.Name))
                + "), so one literal cannot stand for it everywhere.");
        }

        return (found, declarations.Select(d => d.Owner).ToList());
    }

    private static bool IsDeclarationOf(IFieldSymbol field, SyntaxNode literal) =>
        field.DeclaringSyntaxReferences.Any(r =>
            r.SyntaxTree.FilePath == literal.SyntaxTree.FilePath && r.Span.Contains(literal.Span));

    private static bool IsInConstStringDeclaration(SyntaxNode node) =>
        node.Ancestors().Any(a =>
            (a is FieldDeclarationSyntax field && field.Modifiers.Any(SyntaxKind.ConstKeyword))
            || (a is LocalDeclarationStatementSyntax local && local.IsConst));

    private static bool IsInStaticReadonlyInitializer(SyntaxNode node) =>
        node.Ancestors().OfType<FieldDeclarationSyntax>().FirstOrDefault() is { } field
        && field.Modifiers.Any(SyntaxKind.StaticKeyword)
        && field.Modifiers.Any(SyntaxKind.ReadOnlyKeyword);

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

    private sealed record Candidate(
        string Id,
        string Path,
        Document Document,
        SyntaxNode Node,
        string? TypeName,
        string? MemberName,
        int Line,
        string Text,
        string? Rule)
    {
        public ConstantReplacementSite ToSite(bool fullyQualified) =>
            new(Id, Path, Line, TypeName, MemberName, Text, fullyQualified);

        public ConstantReplacementSkip ToSkip(string reason) => new(Id, Path, Line, reason, Text);
    }

    /// <summary>A file or folder filter. A relative path matches the end of a document's path.</summary>
    private static class PathFilter
    {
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
