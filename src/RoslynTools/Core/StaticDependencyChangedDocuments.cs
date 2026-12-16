using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.FlowAnalysis;
using Microsoft.CodeAnalysis.Operations;
using Microsoft.CodeAnalysis.Text;
using static RoslynTools.Core.StaticDependencyIntroductionClosure;

namespace RoslynTools.Core;

/// <summary>
/// Checks the documents a candidate changes for effects that binding the selected calls cannot show:
/// other configurations, published text, and values the compiler derives from source text.
/// </summary>
internal static class StaticDependencyChangedDocuments
{
    internal static async Task<IReadOnlyList<StaticDependencyFinding>> FindAsync(Solution original, Solution candidate,
        CancellationToken cancellationToken)
    {
        var findings = new List<StaticDependencyFinding>();
        foreach (var id in candidate.GetChanges(original).GetProjectChanges().SelectMany(change => change.GetChangedDocuments()))
        {
            var before = original.GetDocument(id)!;
            var after = candidate.GetDocument(id)!;
            // Another configuration compiles different text of a changed document: it can run
            // caller information that the edit moves, or drop an inserted member with its region.
            var root = (await before.GetSyntaxRootAsync(cancellationToken))!;
            foreach (var directive in root.DescendantTrivia(descendIntoTrivia: true)
                         .Where(trivia => trivia.IsKind(SyntaxKind.IfDirectiveTrivia)))
                Add(StaticDependencyConditionalCompilation.Kind, directive.SpanStart,
                    "A changed document compiles differently under other preprocessor symbols, which this configuration cannot verify.");
            if (!await RendersAsVerifiedAsync(after, cancellationToken))
                Add("rendering", 0,
                    "Candidate document text must parse back to the verified syntax tree; a directive beside an edited list can move.");
            if (await FirstChangedDefaultAsync(before, after, cancellationToken) is { } changedDefault)
                Add("compiler-defaults", changedDefault,
                    "Candidate document must preserve compiler-supplied invocation and object-creation argument values.");
            if (await FirstChangedGeneratedInvocationAsync(before, after, cancellationToken) is { } changedInvocation)
                Add("compiler-invocations", changedInvocation,
                    "Candidate document must preserve bound compiler-generated invocations and their arguments.");
            foreach (var (code, start) in await HiddenCallerInformationAsync(before, cancellationToken))
                Add(code, start, code == "compiler-pattern"
                    ? "Candidate document cannot prove unchanged caller information for a list or slice pattern whose indexer takes it: Roslyn does not expose those compiler-supplied values."
                    : "Candidate document cannot prove unchanged caller information for a collection whose Add or spread enumeration methods take it: Roslyn does not expose those compiler-supplied values.");

            void Add(string kind, int spanStart, string message) =>
                findings.Add(new StaticDependencyFinding(kind, before, spanStart, message));
        }
        return findings;
    }

    // Returns the original-document offset of the first compiler-supplied default argument whose
    // bound value differs in the candidate, or null when every one is preserved.
    private static async Task<int?> FirstChangedDefaultAsync(Document original, Document candidate,
        CancellationToken cancellationToken)
    {
        var originalRoot = (await original.GetSyntaxRootAsync(cancellationToken))!;
        var candidateRoot = (await candidate.GetSyntaxRootAsync(cancellationToken))!;
        var originalModel = (await original.GetSemanticModelAsync(cancellationToken))!;
        var candidateModel = (await candidate.GetSemanticModelAsync(cancellationToken))!;
        var before = OmittedDefaults(originalRoot, originalModel, cancellationToken);
        var after = OmittedDefaults(candidateRoot, candidateModel, cancellationToken);
        return FirstDifference(before, after,
            (first, second) => StaticDependencyMappingSemantics.SameArgumentBinding(first, second, compareSyntax: false),
            argument => (argument.Parent ?? argument).Syntax.SpanStart);

        static IArgumentOperation[] OmittedDefaults(SyntaxNode root, SemanticModel model,
            CancellationToken cancellationToken) => root.DescendantNodesAndSelf()
            .Select(node => model.GetOperation(node, cancellationToken))
            .Where(operation => operation is { Parent: null }).Distinct()
            .SelectMany(operation => operation!.DescendantsAndSelf())
            .OfType<IArgumentOperation>()
            .Where(argument => argument.IsImplicit && argument.ArgumentKind == ArgumentKind.DefaultValue)
            .ToArray();
    }

    // Returns the original-document offset of the first compiler-generated invocation (such as a
    // using declaration's Dispose) whose target or default arguments differ in the candidate.
    private static async Task<int?> FirstChangedGeneratedInvocationAsync(Document original, Document candidate,
        CancellationToken cancellationToken)
    {
        var originalRoot = (await original.GetSyntaxRootAsync(cancellationToken))!;
        var candidateRoot = (await candidate.GetSyntaxRootAsync(cancellationToken))!;
        var originalModel = (await original.GetSemanticModelAsync(cancellationToken))!;
        var candidateModel = (await candidate.GetSemanticModelAsync(cancellationToken))!;
        var before = BoundImplicitInvocations(originalRoot, originalModel, cancellationToken);
        var after = BoundImplicitInvocations(candidateRoot, candidateModel, cancellationToken);
        return FirstDifference(before, after, (first, second) =>
                SameSymbol(first.TargetMethod, second.TargetMethod)
                && first.Arguments.Length == second.Arguments.Length
                && SameGeneratedDefaultArguments(first, second),
            invocation => invocation.Syntax.SpanStart);

        static bool SameGeneratedDefaultArguments(IInvocationOperation original, IInvocationOperation candidate)
        {
            var beforeDefaults = original.Arguments.Where(argument => argument.IsImplicit
                && argument.ArgumentKind == ArgumentKind.DefaultValue).ToArray();
            var afterDefaults = candidate.Arguments.Where(argument => argument.IsImplicit
                && argument.ArgumentKind == ArgumentKind.DefaultValue).ToArray();
            return beforeDefaults.Length == afterDefaults.Length
                && beforeDefaults.Zip(afterDefaults).All(pair =>
                    StaticDependencyMappingSemantics.SameArgumentBinding(pair.First, pair.Second,
                        compareSyntax: false));
        }

        static IInvocationOperation[] BoundImplicitInvocations(SyntaxNode root, SemanticModel model,
            CancellationToken cancellationToken)
        {
            var invocations = new List<IInvocationOperation>();
            foreach (var operation in root.DescendantNodesAndSelf()
                         .Select(node => model.GetOperation(node, cancellationToken))
                         .Where(operation => operation is { Parent: null }).Distinct()
                         .Where(operation => operation is IBlockOperation or IConstructorBodyOperation
                             or IMethodBodyOperation or IFieldInitializerOperation or IPropertyInitializerOperation
                             or IParameterInitializerOperation or IAttributeOperation))
            {
                VisitGraph(ControlFlowGraph.Create(operation!.Syntax, model, cancellationToken)!);
            }
            return invocations.ToArray();

            void VisitGraph(ControlFlowGraph graph)
            {
                foreach (var block in graph.Blocks)
                {
                    foreach (var operation in block.Operations)
                        VisitOperation(graph, operation);
                    if (block.BranchValue is { } branch)
                        VisitOperation(graph, branch);
                }
                foreach (var localFunction in graph.LocalFunctions)
                    VisitGraph(graph.GetLocalFunctionControlFlowGraph(localFunction, cancellationToken));
            }

            void VisitOperation(ControlFlowGraph graph, IOperation operation)
            {
                foreach (var nested in operation.DescendantsAndSelf())
                {
                    if (nested is IInvocationOperation { IsImplicit: true } invocation)
                        invocations.Add(invocation);
                    if (nested is IFlowAnonymousFunctionOperation anonymous)
                        VisitGraph(graph.GetAnonymousFunctionControlFlowGraph(anonymous, cancellationToken));
                }
            }
        }
    }

    // IOperation exposes the arguments of a collection expression's constructor or static builder,
    // so the default-value check compares their caller information. It hides the Add call each
    // element lowers to, including in an implicit params collection, so refuse every collection in
    // a changed document whose Add candidates take caller information. The compiler builds arrays,
    // spans and interface targets itself; it calls Add on any other target. Lookup on a type
    // parameter searches its constraints. A spread element hides its enumeration in the same way,
    // and a list or slice pattern names its indexer but hides the indexer's arguments.
    private static async Task<(string Code, int SpanStart)[]> HiddenCallerInformationAsync(Document document,
        CancellationToken cancellationToken)
    {
        var root = (await document.GetSyntaxRootAsync(cancellationToken))!;
        var model = (await document.GetSemanticModelAsync(cancellationToken))!;
        return root.DescendantNodesAndSelf()
            .Select(node => model.GetOperation(node, cancellationToken))
            .Where(operation => operation is { Parent: null }).Distinct()
            .SelectMany(operation => operation!.DescendantsAndSelf())
            .Select(operation => (Code: HiddenCallCode(operation, model), operation.Syntax.SpanStart))
            .Where(site => site.Code is not null)
            .Select(site => (Code: site.Code!, site.SpanStart))
            .Distinct().OrderBy(site => site.SpanStart).ToArray();

        static string? HiddenCallCode(IOperation operation, SemanticModel model) => operation switch
        {
            ICollectionExpressionOperation collection when AddsWithCallerInformation(collection, model) => "compiler-collection",
            ISpreadOperation spread when EnumeratesWithCallerInformation(spread, model) => "compiler-collection",
            IListPatternOperation { IndexerSymbol: IPropertySymbol indexer } when HasCallerInformation(indexer.Parameters) => "compiler-pattern",
            ISlicePatternOperation { SliceSymbol: IPropertySymbol indexer } when HasCallerInformation(indexer.Parameters) => "compiler-pattern",
            _ => null
        };

        static bool AddsWithCallerInformation(ICollectionExpressionOperation collection, SemanticModel model) =>
            collection.ConstructMethod is not { IsStatic: true }
            && collection.Type is { } type && CallsAdd(type)
            && TakesCallerInformation(model, collection, type, "Add");

        // C# allows optional parameters only on an extension GetEnumerator and on the Dispose
        // method of a ref struct enumerator.
        static bool EnumeratesWithCallerInformation(ISpreadOperation spread, SemanticModel model) =>
            spread.Operand.Type is { } source
            && (TakesCallerInformation(model, spread, source, "GetEnumerator")
                || model.LookupSymbols(spread.Syntax.SpanStart, source, "GetEnumerator", includeReducedExtensionMethods: true)
                    .OfType<IMethodSymbol>().Any(method => TakesCallerInformation(model, spread, method.ReturnType, "Dispose")));

        static bool TakesCallerInformation(SemanticModel model, IOperation operation, ITypeSymbol type, string method) =>
            model.LookupSymbols(operation.Syntax.SpanStart, type, method, includeReducedExtensionMethods: true)
                .OfType<IMethodSymbol>().Any(candidate => HasCallerInformation(candidate.Parameters));

        static bool CallsAdd(ITypeSymbol type) => type switch
        {
            ITypeParameterSymbol => true,
            INamedTypeSymbol { TypeKind: TypeKind.Interface } => false,
            INamedTypeSymbol named => named.OriginalDefinition.ToDisplayString() is not ("System.Span<T>"
                or "System.ReadOnlySpan<T>"),
            _ => false
        };

        static bool HasCallerInformation(ImmutableArray<IParameterSymbol> parameters) => parameters.Any(parameter =>
            parameter.GetAttributes().Any(attribute => attribute.AttributeClass is
            {
                Name: "CallerLineNumberAttribute" or "CallerFilePathAttribute" or "CallerMemberNameAttribute"
                    or "CallerArgumentExpressionAttribute"
            } attributeClass
                && attributeClass.ContainingNamespace.ToDisplayString() == "System.Runtime.CompilerServices"));
    }

    // Hosts publish document text, not the verified tree, so the text must parse back to that tree.
    private static async Task<bool> RendersAsVerifiedAsync(Document document, CancellationToken cancellationToken)
    {
        var tree = (await document.GetSyntaxTreeAsync(cancellationToken))!;
        var text = await document.GetTextAsync(cancellationToken);
        var reparsed = CSharpSyntaxTree.ParseText(text, (CSharpParseOptions)tree.Options, tree.FilePath,
            cancellationToken);
        // SyntaxNode.IsEquivalentTo also compares how a list is stored, which differs between the
        // parser and a rewritten tree for the same one-statement block. Both trees print the same
        // text, so each node's, token's and directive's kind and span identify it.
        return !reparsed.GetDiagnostics(cancellationToken).Any(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
            && Shape(await reparsed.GetRootAsync(cancellationToken)).SequenceEqual(Shape(await tree.GetRootAsync(cancellationToken)));

        static IEnumerable<(int Kind, TextSpan Span)> Shape(SyntaxNode root) =>
            root.DescendantNodesAndTokensAndSelf().Select(item => (item.RawKind, item.Span))
                .Concat(root.DescendantTrivia().Where(trivia => trivia.IsDirective).Select(trivia => (trivia.RawKind, trivia.Span)));
    }

    // Anchors at the first differing original item, then at the first unmatched one, else at the
    // given offset when the candidate only adds items.
    internal static int? FirstDifference<T>(IReadOnlyList<T> before, IReadOnlyList<T> after, Func<T, T, bool> same,
        Func<T, int> anchor, int added = 0)
    {
        var shared = Math.Min(before.Count, after.Count);
        for (var index = 0; index < shared; index++)
        {
            if (!same(before[index], after[index]))
                return anchor(before[index]);
        }
        if (before.Count == after.Count)
            return null;
        return before.Count > shared ? anchor(before[shared]) : added;
    }
}
