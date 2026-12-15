using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.FindSymbols;
using Microsoft.CodeAnalysis.FlowAnalysis;
using Microsoft.CodeAnalysis.Operations;
using Microsoft.CodeAnalysis.Text;

namespace RoslynTools.Core;

/// <summary>Original constructor/value closure and independently rebound candidate wiring.</summary>
internal sealed class StaticDependencyIntroductionClosure
{
    private readonly StaticDependencyPreparation _preparation;
    private readonly StaticDependencyIntroductionRequest _request;
    private readonly INamedTypeSymbol _receiverType;
    private readonly List<Creation> _creations = [];
    private readonly List<Constructor> _constructors = [];
    private readonly List<SyntaxAnnotation> _selectedCallAnnotations = [];
    private readonly SyntaxAnnotation _typeAnnotation = new();
    private Document _document = null!;
    private ClassDeclarationSyntax _type = null!;
    private Constructor _root = null!;

    internal StaticDependencyIntroductionClosure(StaticDependencyPreparation preparation,
        StaticDependencyIntroductionRequest request, INamedTypeSymbol receiverType)
    {
        _preparation = preparation;
        _request = request;
        _receiverType = receiverType;
    }

    internal string FieldName => _request.PreferredFieldName;

    internal void RecordSelectedCalls(IEnumerable<SyntaxAnnotation> annotations) =>
        _selectedCallAnnotations.AddRange(annotations);

    internal static string? SelectedReceiverUnsupportedReason(IInvocationOperation call, SemanticModel model,
        CancellationToken cancellationToken)
    {
        // The rewrite introduces this even when the original static call has no
        // consumer receiver. Follow operations so implicit query functions count,
        // while eagerly evaluated query sources remain outside those functions.
        IOperation body = call;
        for (var parent = call.Parent; parent is not null; parent = parent.Parent)
        {
            if (parent is IAnonymousFunctionOperation or ILocalFunctionOperation)
                return "The selected replacement would capture the consumer instance in a deferred function; move the selected call outside deferred functions.";
            body = parent;
        }
        if (model.GetEnclosingSymbol(call.Syntax.SpanStart, cancellationToken) is IMethodSymbol method
            && (method.IsAsync || IsIterator(body, method, model, cancellationToken)))
            return "The selected replacement would retain the consumer instance in an async or iterator state machine; move the selected call to an ordinary synchronous member.";
        return null;
    }

    internal async Task<IReadOnlyList<StaticDependencySite>> AnalyzeAsync(
        IReadOnlyList<IParameterSymbol> callers, CancellationToken cancellationToken)
    {
        var type = _preparation.Type;
        if (type.DeclaredAccessibility != Accessibility.Internal || !type.IsSealed || type.Arity != 0
            || type.ContainingType is not null || type.BaseType?.SpecialType != SpecialType.System_Object
            || type.Interfaces.Length != 0 || type.DeclaringSyntaxReferences.Length == 0 || type.GetAttributes().Length != 0)
            return [Block("type-shape", "Only an internal sealed, nongeneric, top-level class without base types, interfaces or attributes is supported.")];
        if (type.ContainingAssembly.GetAttributes().Any(attribute => attribute.AttributeClass?.ToDisplayString()
                == "System.Runtime.CompilerServices.InternalsVisibleToAttribute"))
            return [Block("type-shape", "InternalsVisibleTo lets another assembly construct the class, so its callers cannot all be known.")];
        if (type.GetMembers().OfType<IMethodSymbol>().Any(method => method.MethodKind == MethodKind.Destructor))
            return [Block("finalizer", "Select a consumer without a finalizer; runtime finalization cannot be confined to the declared dependency lifetime.")];
        var declarations = new List<(ClassDeclarationSyntax Syntax, Document Document)>();
        foreach (var reference in type.DeclaringSyntaxReferences
                     .OrderBy(reference => _preparation.Original.GetDocument(reference.SyntaxTree)?.FilePath
                         ?? reference.SyntaxTree.FilePath, StringComparer.Ordinal)
                     .ThenBy(reference => reference.Span.Start))
        {
            if (await reference.GetSyntaxAsync(cancellationToken) is not ClassDeclarationSyntax declaration
                || declaration.ParameterList is not null || declaration.BaseList is not null
                || (type.DeclaringSyntaxReferences.Length > 1 && !declaration.Modifiers.Any(SyntaxKind.PartialKeyword)))
                return [Block("declaration", "Only ordinary class declarations without primary constructors are supported.")];
            var document = _preparation.Original.GetDocument(declaration.SyntaxTree);
            if (document is null || document is SourceGeneratedDocument
                || document.Project.Id != _preparation.Project.Id || !HasUniquePath(document))
                return [Block("document", "Every class declaration must have one authored, unambiguous document path in the selected project.")];
            declarations.Add((declaration, document));
        }
        if (type.StaticConstructors.Length != 0)
            return [Block("constructors", "A static constructor, including the one a static field initializer implies, is outside this slice.")];
        if (type.InstanceConstructors.Length == 0 || type.InstanceConstructors.Any(method => method.IsImplicitlyDeclared))
            return [Block("constructors", "Every instance constructor must be explicitly declared in the selected type.")];
        foreach (var symbol in type.InstanceConstructors)
        {
            if (symbol.PartialDefinitionPart is not null || symbol.PartialImplementationPart is not null
                || symbol.DeclaringSyntaxReferences.Length != 1)
                return [Block("constructor-shape", "Only ordinary, non-partial constructors are supported.")];
            var syntax = await symbol.DeclaringSyntaxReferences[0].GetSyntaxAsync(cancellationToken);
            if (syntax is not ConstructorDeclarationSyntax { Body: not null } constructor
                || constructor.Modifiers.Any(SyntaxKind.PartialKeyword)
                || constructor.Initializer is { } initializer && !initializer.IsKind(SyntaxKind.ThisConstructorInitializer)
                || symbol.IsVararg || symbol.GetAttributes().Length != 0
                || symbol.Parameters.Any(parameter => parameter.RefKind != RefKind.None || parameter.IsOptional || parameter.IsParams))
                return [Block("constructor-shape", "Only ordinary block-bodied constructors with optional this(...) forwarding and ordinary parameters are supported.")];
            var owner = declarations.Single(part => part.Syntax.SyntaxTree == constructor.SyntaxTree
                && part.Syntax.Span.Contains(constructor.Span));
            var model = (await owner.Document.GetSemanticModelAsync(cancellationToken))!;
            var target = constructor.Initializer is null ? null
                : model.GetSymbolInfo(constructor.Initializer, cancellationToken).Symbol as IMethodSymbol;
            _constructors.Add(new Constructor(owner.Document, constructor, symbol, target, new SyntaxAnnotation()));
        }
        _constructors.Sort((first, second) =>
        {
            var path = StringComparer.Ordinal.Compare(first.Document.FilePath, second.Document.FilePath);
            return path != 0 ? path : first.Syntax.SpanStart.CompareTo(second.Syntax.SpanStart);
        });
        if (_constructors.GroupBy(item => item.Symbol.GetDocumentationCommentId())
            .Any(group => group.Count() > 1))
            return [Block("constructors", "Constructor documentation identities must be unique within the selected type.")];
        var roots = _constructors.Where(item => item.Syntax.Initializer is null).ToArray();
        bool ReachesRoot(Constructor start)
        {
            var seen = new HashSet<Constructor>();
            var current = start;
            while (current.Target is not null && seen.Add(current))
                current = _constructors.Single(item => SameSymbol(item.Symbol, current.Target));
            return ReferenceEquals(current, roots[0]);
        }
        var invalidRootsOrTargets = roots.Length != 1 || _constructors.Any(item => item.Syntax.Initializer is not null
            && (item.Target is null || !_constructors.Any(other => SameSymbol(other.Symbol, item.Target))));
        if (invalidRootsOrTargets || _constructors.Any(item => !ReachesRoot(item)))
            return [Block("constructors", "The constructor chain must have exactly one root, resolve each this(...) target, and be acyclic.")];
        _root = roots[0];
        var rootOwner = declarations.Single(part => part.Syntax.SyntaxTree == _root.Syntax.SyntaxTree
            && part.Syntax.Span.Contains(_root.Syntax.Span));
        _type = rootOwner.Syntax;
        _document = rootOwner.Document;
        if (_request.ExistingReceiverFieldDocumentationId is not null
            || !IsUsableName(FieldName) || !IsUsableName(_request.PreferredParameterName)
            || FieldName == _request.PreferredParameterName || type.GetMembers(FieldName).Length != 0
            || declarations.Any(part => part.Syntax.DescendantTokens().Any(token =>
                token.IsKind(SyntaxKind.IdentifierToken) && token.ValueText == FieldName))
            || _constructors.Any(item => item.Syntax.DescendantTokens().Any(token =>
                token.IsKind(SyntaxKind.IdentifierToken) && token.ValueText == _request.PreferredParameterName)))
            return [Block("names", "Use unused field and constructor-parameter identifiers; existing receiver reuse is outside this slice.")];

        var blockers = new List<StaticDependencySite>();
        var disabled = new List<(Document Document, SyntaxTrivia Trivia)>();
        var lateBound = new Dictionary<ProjectId, HashSet<string>>();
        // Inventory both explicit and target-typed constructions, including generated and
        // other-project contexts. Unsupported uses block rather than disappearing from closure.
        foreach (var project in _preparation.Original.Projects.OrderBy(project => project.FilePath, StringComparer.Ordinal))
        {
            var generated = await project.GetSourceGeneratedDocumentsAsync(cancellationToken);
            foreach (var document in project.Documents.Concat(generated).OrderBy(document => document.FilePath, StringComparer.Ordinal))
            {
                var root = (await document.GetSyntaxRootAsync(cancellationToken))!;
                var model = (await document.GetSemanticModelAsync(cancellationToken))!;
                foreach (var name in root.DescendantNodes().OfType<SimpleNameSyntax>())
                {
                    if (model.GetSymbolInfo(name, cancellationToken).Symbol is { } symbol && IsReflectionBoundary(symbol)
                        || model.GetMemberGroup(name, cancellationToken).Any(IsReflectionBoundary)
                        || IsLateBoundReflection(name, model, lateBound, project.Id, cancellationToken))
                        blockers.Add(Block("reflection:" + document.FilePath + ":" + name.SpanStart,
                            "Reflection or runtime activation prevents a complete static constructor closure."));
                }
                // Inactive #if text is not compiled here, so no check above sees what another
                // configuration constructs or which caller lines it records. Text in a document
                // that declares the consumer is refused; elsewhere, text that names it.
                var declaresConsumer = type.DeclaringSyntaxReferences.Any(reference =>
                    string.Equals(reference.SyntaxTree.FilePath, document.FilePath, StringComparison.Ordinal));
                foreach (var trivia in root.DescendantTrivia(descendIntoTrivia: true)
                             .Where(trivia => trivia.IsKind(SyntaxKind.DisabledTextTrivia)))
                {
                    if (declaresConsumer)
                        blockers.Add(BlockAt("conditional-compilation", document, trivia.SpanStart,
                            "Inactive conditional text in a consumer document can record caller information that the inserted field moves."));
                    else
                        disabled.Add((document, trivia));
                }
                // An authored interceptor names a source position, which the inserted field and
                // assignment can move. A generated interceptor whose location moves changes generator
                // output, which the generated-drift check refuses.
                if (document is not SourceGeneratedDocument)
                    foreach (var attribute in root.DescendantNodes().OfType<AttributeSyntax>())
                    {
                        if (model.GetSymbolInfo(attribute, cancellationToken).Symbol?.ContainingType is
                            { Name: "InterceptsLocationAttribute" } attributeType
                            && attributeType.ContainingNamespace.ToDisplayString() == "System.Runtime.CompilerServices")
                            blockers.Add(Block("interceptor:" + document.FilePath + ":" + attribute.SpanStart,
                                "An authored interceptor names a source location that the introduction can move."));
                    }
                foreach (var creation in root.DescendantNodes().OfType<BaseObjectCreationExpressionSyntax>())
                {
                    if (model.GetOperation(creation, cancellationToken) is not IObjectCreationOperation operation
                        || !SameSymbol(operation.Constructor?.ContainingType, type))
                        continue;
                    var methodSyntax = creation.Ancestors().OfType<MethodDeclarationSyntax>().FirstOrDefault();
                    var method = methodSyntax is null ? null : model.GetDeclaredSymbol(methodSyntax, cancellationToken);
                    var bindings = callers.Where(parameter => SameSymbol(parameter.ContainingSymbol, method)).ToArray();
                    if (creation is not ObjectCreationExpressionSyntax explicitCreation
                        || document is SourceGeneratedDocument || document.Project.Id != _preparation.Project.Id
                        || !HasUniquePath(document) || !_constructors.Any(item => SameSymbol(operation.Constructor, item.Symbol))
                        || method is null || method.IsGenericMethod || method.ContainingType is not { IsGenericType: false }
                        || method.MethodKind != MethodKind.Ordinary
                        || method.DeclaringSyntaxReferences.Length != 1 || method.GetAttributes().Length != 0
                        || creation.Ancestors().Any(node => node is AnonymousFunctionExpressionSyntax or LocalFunctionStatementSyntax)
                        || bindings.Length != 1 || explicitCreation.Initializer is not null
                        || operation.Arguments.Any(argument => argument.IsImplicit)
                        || !IsConfinedLocal(explicitCreation, methodSyntax!, model, cancellationToken))
                    {
                        blockers.Add(Block("consumer:" + document.FilePath + ":" + creation.SpanStart,
                            "Every creation must be an explicitly bound ordinary caller's confined local; escaping, generated, external and unsupported consumers are refused."));
                        continue;
                    }
                    var callerOperation = model.GetOperation(methodSyntax!, cancellationToken)!;
                    var isIterator = IsIterator(callerOperation, method, model, cancellationToken);
                    // Confined source locals can still be retained by compiler-generated
                    // caller state machines. This slice admits only synchronous callers.
                    if (method.IsAsync || isIterator)
                    {
                        var form = method.IsAsync ? (isIterator ? "async iterator" : "async") : "iterator";
                        blockers.Add(Block("caller-state-machine:" + document.FilePath + ":" + creation.SpanStart,
                            "The " + form + " caller state machine can retain the consumer local; construct and use the consumer in an ordinary synchronous caller."));
                        continue;
                    }
                    _creations.Add(new Creation(document, explicitCreation, operation, bindings[0], new SyntaxAnnotation()));
                }
            }
        }

        foreach (var (document, trivia) in disabled)
        {
            if (NamesConsumer(trivia, type.Name))
                blockers.Add(BlockAt("conditional-compilation", document, trivia.SpanStart,
                    "Inactive conditional text names the consumer; another configuration can construct or activate it outside the closure."));
        }

        // Type references account for contexts that are not object-creation operations:
        // typeof/nameof, declarations, generic activation, DI and other escaped surfaces.
        var references = await SymbolFinder.FindReferencesAsync(type, _preparation.Original, cancellationToken: cancellationToken);
        foreach (var reference in references.SelectMany(reference => reference.Locations))
        {
            if (!_creations.Any(creation => creation.Document.Id == reference.Document.Id
                && (creation.Node.Type.Span.Contains(reference.Location.SourceSpan)
                    || creation.Node.Parent?.Parent?.Parent is VariableDeclarationSyntax local
                    && local.Type.Span.Contains(reference.Location.SourceSpan)))
                && !_constructors.Any(item => item.Document.Id == reference.Document.Id
                    && item.Syntax.Initializer is { } initializer
                    && initializer.ThisOrBaseKeyword.Span.Contains(reference.Location.SourceSpan)))
                blockers.Add(Block("type-use:" + reference.Document.FilePath + ":" + reference.Location.SourceSpan.Start,
                    "A consumer type reference is outside the admitted explicit creation closure."));
        }
        if (_creations.Count == 0)
            blockers.Add(Block("callers", "At least one completely known, explicitly parameter-bound constructor caller is required."));
        if (callers.Any(caller => !_creations.Any(creation => SameSymbol(creation.Parameter, caller))))
            blockers.Add(Block("caller-binding", "Every declared caller parameter must own an admitted creation."));

        // A selected instance may not escape through any authored declaration.
        foreach (var (declaration, document) in declarations)
        {
            var typeModel = (await document.GetSemanticModelAsync(cancellationToken))!;
            // Discover operation roots, including initializers and accessors, then walk
            // their actual trees: query selectors have no lambda syntax to inventory.
            var typeOperations = declaration.DescendantNodes()
                .Select(node => typeModel.GetOperation(node, cancellationToken))
                .Where(operation => operation is { Parent: null }).Distinct()
                .SelectMany(operation => operation!.DescendantsAndSelf());
            foreach (var deferred in typeOperations
                         .Where(operation => operation is IAnonymousFunctionOperation or ILocalFunctionOperation))
            {
                var capture = deferred.Descendants().OfType<IInstanceReferenceOperation>()
                    .FirstOrDefault(instance => IsConsumerInstance(instance, typeModel, cancellationToken));
                if (capture is not null)
                {
                    var form = deferred is ILocalFunctionOperation ? "local function"
                        : deferred.Syntax.AncestorsAndSelf().Any(node => node is QueryExpressionSyntax) ? "query selector" : "lambda";
                    var receiver = capture.IsImplicit ? "Implicit" : "Explicit";
                    var code = capture.IsImplicit ? "implicit-instance-capture" : "explicit-instance-capture";
                    blockers.Add(BlockAt(code, document, deferred.Syntax.SpanStart,
                        receiver + " instance capture in a " + form + " is unsupported; keep consumer instance access outside deferred functions."));
                }
            }
            foreach (var member in declaration.DescendantNodes()
                         .Where(node => node is MethodDeclarationSyntax or AccessorDeclarationSyntax))
            {
                if (typeModel.GetDeclaredSymbol(member, cancellationToken) is not IMethodSymbol method
                    || !SameSymbol(method.ContainingType, type)
                    || typeModel.GetOperation(member, cancellationToken) is not { } memberOperation)
                    continue;
                var operations = memberOperation.Descendants().ToArray();
                var isIterator = IsIterator(memberOperation, method, typeModel, cancellationToken);
                // No suspension/lifetime proof is attempted: any selected-instance access in
                // an async or iterator member is outside this bounded constructor closure.
                // Nested functions' yields do not turn an ordinary member into an iterator.
                if ((method.IsAsync || isIterator) && operations.OfType<IInstanceReferenceOperation>()
                        .Any(instance => IsConsumerInstance(instance, typeModel, cancellationToken)))
                {
                    var form = method.IsAsync ? (isIterator ? "async iterator" : "async") : "iterator";
                    blockers.Add(BlockAt("state-machine-capture", document, member.SpanStart,
                        "The " + form + " state machine can retain the consumer instance; keep instance access in ordinary synchronous members."));
                }
            }
            foreach (var self in declaration.DescendantNodes().OfType<ThisExpressionSyntax>())
            {
                if (self.Parent is not MemberAccessExpressionSyntax member || member.Expression != self
                    || typeModel.GetSymbolInfo(member, cancellationToken).Symbol is not IFieldSymbol)
                    blockers.Add(BlockAt("self-escape", document, self.SpanStart,
                        "Explicit self values outside field access are unsupported."));
            }
            foreach (var name in declaration.DescendantNodes().OfType<SimpleNameSyntax>())
            {
                var expression = name.Parent is MemberAccessExpressionSyntax member && member.Name == name ? (SyntaxNode)member : name;
                if (typeModel.GetOperation(expression, cancellationToken) is IMethodReferenceOperation method
                    && IsConsumerInstance(method.Instance, typeModel, cancellationToken))
                    blockers.Add(BlockAt("method-escape", document, name.SpanStart,
                        "Instance method groups can escape the consumer and are unsupported."));
            }
            foreach (var invocation in declaration.DescendantNodes().OfType<InvocationExpressionSyntax>())
            {
                if (typeModel.GetOperation(invocation, cancellationToken) is IInvocationOperation call
                    && IsConsumerInstance(call.Instance, typeModel, cancellationToken) && !SameSymbol(call.TargetMethod.ContainingType, type))
                    blockers.Add(BlockAt("inherited-instance", document, invocation.SpanStart,
                        "Inherited instance calls can expose runtime identity or clone the consumer and are unsupported."));
            }
        }
        // One site can be found more than once: an aliased type reference, or a file linked into
        // several projects. The identifier names the site, so report it once.
        return blockers.DistinctBy(blocker => blocker.Id, StringComparer.Ordinal).ToArray();
    }

    private bool IsConsumerInstance(IOperation? operation, SemanticModel model,
        CancellationToken cancellationToken) => operation is IInstanceReferenceOperation
        {
            ReferenceKind: InstanceReferenceKind.ContainingTypeInstance
        } instance && (SameSymbol(instance.Type, _preparation.Type)
        // An explicit base receiver has the base type as its static type; the
        // enclosing semantic owner distinguishes this consumer from nested types.
        || instance.Syntax is BaseExpressionSyntax
        && SameSymbol(model.GetEnclosingSymbol(instance.Syntax.SpanStart, cancellationToken)?.ContainingType, _preparation.Type));

    private static bool IsIterator(IOperation body, IMethodSymbol method, SemanticModel model,
        CancellationToken cancellationToken) => body.Descendants().Any(operation =>
        (operation.Kind is OperationKind.YieldReturn or OperationKind.YieldBreak)
        && SymbolEqualityComparer.Default.Equals(model.GetEnclosingSymbol(operation.Syntax.SpanStart, cancellationToken), method));

    private bool IsConfinedLocal(ObjectCreationExpressionSyntax creation, MethodDeclarationSyntax method,
        SemanticModel model, CancellationToken cancellationToken)
    {
        if (creation.Parent is not EqualsValueClauseSyntax { Parent: VariableDeclaratorSyntax variable }
            || variable.Parent is not VariableDeclarationSyntax { Parent: LocalDeclarationStatementSyntax local } declaration
            || declaration.Variables.Count != 1 || !declaration.Type.IsVar
            || !local.UsingKeyword.IsKind(SyntaxKind.None) || !local.AwaitKeyword.IsKind(SyntaxKind.None)
            || model.GetDeclaredSymbol(variable, cancellationToken) is not ILocalSymbol symbol)
            return false;
        foreach (var identifier in method.DescendantNodes().OfType<IdentifierNameSyntax>())
        {
            if (!SymbolEqualityComparer.Default.Equals(model.GetSymbolInfo(identifier, cancellationToken).Symbol, symbol))
                continue;
            if (identifier.Parent is not MemberAccessExpressionSyntax member || member.Expression != identifier
                || member.Parent is not InvocationExpressionSyntax invocation || invocation.Expression != member
                || model.GetOperation(invocation, cancellationToken) is not IInvocationOperation call
                || !SameSymbol(call.TargetMethod.ContainingType, _preparation.Type)
                || call.TargetMethod.IsStatic || call.TargetMethod.IsVirtual || call.TargetMethod.IsGenericMethod
                || call.TargetMethod.ReturnsByRef || call.TargetMethod.ReturnsByRefReadonly
                || SameSymbol(call.TargetMethod.ReturnType, _preparation.Type))
                return false;
            // Compiler-generated query functions can capture this exact bound local
            // even when no enclosing lambda or local function appears in the syntax.
            for (IOperation? parent = call.Parent; parent is not null; parent = parent.Parent)
            {
                if (parent is IAnonymousFunctionOperation or ILocalFunctionOperation)
                    return false;
            }
        }
        return true;
    }

    internal async Task<Solution> IntroduceAsync(Solution annotated, CancellationToken cancellationToken)
    {
        var candidate = annotated;
        foreach (var id in _creations.Select(creation => creation.Document.Id)
                     .Concat(_constructors.Select(item => item.Document.Id)).Distinct())
        {
            var root = (await candidate.GetDocument(id)!.GetSyntaxRootAsync(cancellationToken))!;
            var nodes = new Dictionary<SyntaxNode, Func<SyntaxNode, SyntaxNode>>();
            if (id == _document.Id)
            {
                var type = root.DescendantNodes().OfType<ClassDeclarationSyntax>().Single(node => node.Span == _type.Span);
                nodes.Add(type, current =>
                {
                    var field = SyntaxFactory.ParseMemberDeclaration(
                        $"private readonly {_receiverType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)} {FieldName};")!
                        .WithLeadingTrivia(SyntaxFactory.ParseLeadingTrivia("    ")).WithTrailingTrivia(SyntaxFactory.LineFeed);
                    return ((ClassDeclarationSyntax)current).WithMembers(((ClassDeclarationSyntax)current).Members.Insert(0, field))
                        .WithAdditionalAnnotations(_typeAnnotation);
                });
            }
            foreach (var item in _constructors.Where(item => item.Document.Id == id))
            {
                var constructor = root.DescendantNodes().OfType<ConstructorDeclarationSyntax>()
                    .Single(node => node.Span == item.Syntax.Span);
                nodes.Add(constructor, current =>
                {
                    var changed = (ConstructorDeclarationSyntax)current;
                    var parameter = SyntaxFactory.Parameter(SyntaxFactory.Identifier(_request.PreferredParameterName))
                        .WithType(SyntaxFactory.ParseTypeName(_receiverType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat))
                            .WithTrailingTrivia(SyntaxFactory.Space)).WithLeadingTrivia(SyntaxFactory.Space);
                    changed = changed.WithParameterList(changed.ParameterList.AddParameters(parameter));
                    if (item.Target is null)
                    {
                        var assignment = SyntaxFactory.ParseStatement($"this.{FieldName} = {_request.PreferredParameterName};")
                            .WithLeadingTrivia(SyntaxFactory.ParseLeadingTrivia("        "))
                            .WithTrailingTrivia(SyntaxFactory.LineFeed);
                        changed = changed.WithBody(changed.Body!.WithStatements(changed.Body.Statements.Insert(0, assignment)));
                    }
                    else
                    {
                        var argument = SyntaxFactory.Argument(SyntaxFactory.ParseExpression(Escape(_request.PreferredParameterName)))
                            .WithNameColon(SyntaxFactory.NameColon(SyntaxFactory.IdentifierName(_request.PreferredParameterName))
                                .WithTrailingTrivia(SyntaxFactory.Space))
                            .WithLeadingTrivia(SyntaxFactory.Space);
                        changed = changed.WithInitializer(changed.Initializer!.WithArgumentList(
                            changed.Initializer.ArgumentList.AddArguments(argument)));
                    }
                    return changed.WithAdditionalAnnotations(item.Annotation);
                });
            }
            foreach (var creation in _creations.Where(creation => creation.Document.Id == id))
            {
                var node = root.DescendantNodes().OfType<ObjectCreationExpressionSyntax>().Single(node => node.Span == creation.Node.Span);
                nodes.Add(node, current =>
                {
                    var changed = (ObjectCreationExpressionSyntax)current;
                    var argument = SyntaxFactory.Argument(SyntaxFactory.ParseExpression(Escape(creation.Parameter.Name)))
                        .WithNameColon(SyntaxFactory.NameColon(SyntaxFactory.IdentifierName(_request.PreferredParameterName))
                            .WithTrailingTrivia(SyntaxFactory.Space)).WithLeadingTrivia(SyntaxFactory.Space);
                    return changed.WithArgumentList(changed.ArgumentList!.AddArguments(argument))
                        .WithAdditionalAnnotations(creation.Annotation);
                });
            }
            root = root.ReplaceNodes(nodes.Keys, (before, current) => nodes[before](current));
            candidate = candidate.WithDocumentSyntaxRoot(id, root);
        }
        return candidate;
    }

    internal async Task<(IReadOnlyList<StaticDependencyClosureChange> Changes, IReadOnlyList<StaticDependencySite> Blockers)> VerifyAsync(
        Solution candidate, CancellationToken cancellationToken)
    {
        var blockers = new List<StaticDependencySite>();
        var changes = new List<StaticDependencyClosureChange>();
        var document = candidate.GetDocument(_document.Id)!;
        var root = (await document.GetSyntaxRootAsync(cancellationToken))!;
        var model = (await document.GetSemanticModelAsync(cancellationToken))!;
        var type = (ClassDeclarationSyntax)root.GetAnnotatedNodes(_typeAnnotation).Single();
        var typeSymbol = model.GetDeclaredSymbol(type, cancellationToken)!;
        var fields = typeSymbol.GetMembers(FieldName).OfType<IFieldSymbol>().ToArray();
        var receiver = fields.Length == 1 ? fields[0] : null;
        if (receiver is not { IsReadOnly: true, IsStatic: false, DeclaredAccessibility: Accessibility.Private }
            || receiver.DeclaringSyntaxReferences.Length != 1
            || receiver.DeclaringSyntaxReferences[0].GetSyntax(cancellationToken)
                is not VariableDeclaratorSyntax { Initializer: null }
            || !SameSymbol(receiver.Type, _receiverType))
            blockers.Add(Block("wiring", "Candidate must declare the exact private readonly reader field without an initializer."));
        if (blockers.Count != 0)
            return ([], blockers);

        changes.Add(Change(StaticDependencyClosureChangeKind.Field, _document, _type, null,
            receiver!.GetDocumentationCommentId()!, "Introduce the private readonly reader field."));
        var rebound = new List<(Constructor Original, IMethodSymbol Symbol,
            ConstructorDeclarationSyntax Syntax, SemanticModel Model)>();
        foreach (var item in _constructors)
        {
            var constructorDocument = candidate.GetDocument(item.Document.Id)!;
            var constructorRoot = (await constructorDocument.GetSyntaxRootAsync(cancellationToken))!;
            var constructorModel = (await constructorDocument.GetSemanticModelAsync(cancellationToken))!;
            var constructor = (ConstructorDeclarationSyntax)constructorRoot.GetAnnotatedNodes(item.Annotation).Single();
            var symbol = constructorModel.GetDeclaredSymbol(constructor, cancellationToken)!;
            if (symbol.Parameters.Length != item.Symbol.Parameters.Length + 1)
            {
                blockers.Add(BlockAt("wiring", item.Document, item.Syntax.SpanStart,
                    "Candidate constructor must preserve the original parameters and append the exact reader parameter."));
                continue;
            }
            var parameter = symbol.Parameters[^1];
            if (parameter.Name != _request.PreferredParameterName || parameter.Ordinal != item.Symbol.Parameters.Length
                || !SameSymbol(parameter.Type, _receiverType) || parameter.IsOptional || parameter.IsParams
                || parameter.RefKind != RefKind.None
                || !item.Symbol.Parameters.Zip(symbol.Parameters).All(pair =>
                    pair.First.Name == pair.Second.Name && pair.First.RefKind == pair.Second.RefKind
                    && SameSymbol(pair.First.Type, pair.Second.Type)))
            {
                blockers.Add(BlockAt("wiring", item.Document, item.Syntax.SpanStart,
                    "Candidate constructor must preserve the original parameters and append the exact reader parameter."));
                continue;
            }
            rebound.Add((item, symbol, constructor, constructorModel));
        }
        if (blockers.Count != 0)
            return ([], blockers);

        foreach (var (item, symbol, constructor, constructorModel) in rebound)
        {
            var parameter = symbol.Parameters[^1];
            var candidateId = symbol.GetDocumentationCommentId()!;
            var originalModel = (await item.Document.GetSemanticModelAsync(cancellationToken))!;
            changes.Add(Change(StaticDependencyClosureChangeKind.ConstructorParameter, item.Document, item.Syntax,
                item.Symbol.GetDocumentationCommentId(), candidateId, "Append the explicitly typed reader parameter."));
            if (ReferenceEquals(item, _root))
            {
                if (constructor.Initializer is not null
                    || constructor.Body!.Statements.Count != item.Syntax.Body!.Statements.Count + 1
                    || constructorModel.GetOperation(constructor.Body.Statements[0], cancellationToken) is not IExpressionStatementOperation
                    {
                        Operation: ISimpleAssignmentOperation
                        {
                            Target: IFieldReferenceOperation { Instance: IInstanceReferenceOperation } target,
                            Value: IParameterReferenceOperation value
                        }
                    }
                    || !SameSymbol(target.Field, receiver) || !SymbolEqualityComparer.Default.Equals(value.Parameter, parameter))
                    blockers.Add(BlockAt("wiring", item.Document, item.Syntax.SpanStart,
                        "Candidate root must store the reader before its original body statements."));
                changes.Add(Change(StaticDependencyClosureChangeKind.ConstructorAssignment, item.Document, item.Syntax,
                    item.Symbol.GetDocumentationCommentId(), candidateId, "Assign the reader before all original constructor body uses."));
            }
            else
            {
                var before = item.Syntax.Initializer!;
                var after = constructor.Initializer;
                var target = after is null ? null : constructorModel.GetSymbolInfo(after, cancellationToken).Symbol;
                var originalCall = originalModel.GetOperation(before, cancellationToken) as IInvocationOperation;
                var candidateCall = after is null ? null
                    : constructorModel.GetOperation(after, cancellationToken) as IInvocationOperation;
                var expected = rebound.Single(pair => SameSymbol(pair.Original.Symbol, item.Target)).Symbol;
                if (after is null || !SameSymbol(target, expected)
                    || originalCall is null || candidateCall is null
                    || candidateCall.Arguments.Length != originalCall.Arguments.Length + 1
                    || !originalCall.Arguments.Zip(candidateCall.Arguments).All(pair =>
                        StaticDependencyMappingSemantics.SameArgumentBinding(pair.First, pair.Second))
                    || after.ArgumentList.Arguments.Count != before.ArgumentList.Arguments.Count + 1
                    || !before.ArgumentList.Arguments.Select(argument => argument.ToString()).SequenceEqual(
                        after.ArgumentList.Arguments.Take(before.ArgumentList.Arguments.Count)
                            .Select(argument => argument.ToString()), StringComparer.Ordinal)
                    || candidateCall.Arguments[^1] is not
                    {
                        Parameter: { } destination, InConversion.IsIdentity: true,
                        Value: IParameterReferenceOperation forwarded
                    }
                    || destination.Ordinal != expected.Parameters.Length - 1
                    || !SymbolEqualityComparer.Default.Equals(forwarded.Parameter, parameter)
                    || constructor.Body!.Statements.Count != item.Syntax.Body!.Statements.Count
                    || constructorModel.GetOperation(constructor.Body, cancellationToken)?.DescendantsAndSelf()
                        .OfType<IAssignmentOperation>().Any(assignment =>
                            TargetsReaderStorage(assignment.Target, receiver)) == true
                    || constructorModel.GetOperation(constructor.Body, cancellationToken)?.DescendantsAndSelf()
                        .OfType<IArgumentOperation>().Any(argument => argument.Parameter is { RefKind: not RefKind.None }
                            && TargetsReaderStorage(argument.Value, receiver)) == true
                    || constructor.Body.DescendantNodes().OfType<RefExpressionSyntax>().Any(reference =>
                        constructorModel.GetOperation(reference.Expression, cancellationToken) is IFieldReferenceOperation field
                        && SameSymbol(field.Field, receiver))
                    || constructor.Body.DescendantNodes().OfType<MakeRefExpressionSyntax>().Any(reference =>
                        constructorModel.GetOperation(reference.Expression, cancellationToken) is { } storage
                        && TargetsReaderStorage(storage, receiver)))
                    blockers.Add(BlockAt("forwarding", item.Document, item.Syntax.SpanStart,
                        "Candidate forwarding must preserve its target and original arguments, forward the reader, and leave its body without reader writes or reference escapes."));
                changes.Add(Change(StaticDependencyClosureChangeKind.ConstructorForwarding, item.Document, before,
                    item.Symbol.GetDocumentationCommentId(), candidateId, "Forward the appended reader through this(...)."));
            }
            if (FirstChangedBodyInvocation(item.Syntax.Body!, originalModel, constructor.Body!, constructorModel,
                    ReferenceEquals(item, _root), cancellationToken) is { } changedArguments)
                blockers.Add(BlockAt("compiler-arguments", item.Document, changedArguments,
                    "Candidate constructor body must preserve compiler-supplied invocation arguments and their bound values."));
        }
        var rootConstructor = rebound.Single(item => ReferenceEquals(item.Original, _root));
        var firstRootStatement = rootConstructor.Syntax.Body!.Statements.FirstOrDefault();
        var rootAssignment = firstRootStatement is null ? null
            : (rootConstructor.Model.GetOperation(firstRootStatement, cancellationToken)
                as IExpressionStatementOperation)?.Operation as ISimpleAssignmentOperation;
        foreach (var declarationReference in typeSymbol.DeclaringSyntaxReferences)
        {
            var declaration = (ClassDeclarationSyntax)(await declarationReference.GetSyntaxAsync(cancellationToken));
            var declarationDocument = candidate.GetDocument(declaration.SyntaxTree)!;
            var declarationModel = (await declarationDocument.GetSemanticModelAsync(cancellationToken))!;
            var references = declaration.DescendantNodes()
                .Select(node => declarationModel.GetOperation(node, cancellationToken))
                .Where(operation => operation is { Parent: null }).Distinct()
                .SelectMany(operation => operation!.DescendantsAndSelf())
                .OfType<IFieldReferenceOperation>()
                .Where(field => SameSymbol(field.Field, receiver));
            foreach (var field in references)
            {
                var isRootAssignment = declarationDocument.Id == rootConstructor.Original.Document.Id
                    && rootAssignment is { Target: IFieldReferenceOperation rootField }
                    && rootField.Syntax.Span == field.Syntax.Span
                    && rootField.Syntax.SyntaxTree == field.Syntax.SyntaxTree;
                var isMappedReceiver = field.Parent is IInvocationOperation invocation
                    && ReferenceEquals(invocation.Instance, field)
                    && StaticDependencyMappingSemantics.Matches(invocation.TargetMethod, _request.Mapping.Target)
                    && _selectedCallAnnotations.Any(annotation => invocation.Syntax.HasAnnotation(annotation));
                if (!isRootAssignment && !isMappedReceiver)
                    blockers.Add(BlockAt("reader-use", declarationDocument, field.Syntax.SpanStart,
                        "Candidate reader field may only be assigned by the root's first statement or receive the exact mapped target call at a selected site."));
            }
        }
        foreach (var id in candidate.GetChanges(_preparation.Original).GetProjectChanges()
                     .SelectMany(change => change.GetChangedDocuments()))
        {
            var originalDocument = _preparation.Original.GetDocument(id)!;
            var candidateDocument = candidate.GetDocument(id)!;
            // Another configuration compiles different text of a changed document: it can run
            // caller information that the edit moves, or drop an inserted member with its region.
            var originalRoot = (await originalDocument.GetSyntaxRootAsync(cancellationToken))!;
            foreach (var directive in originalRoot.DescendantTrivia(descendIntoTrivia: true)
                         .Where(trivia => trivia.IsKind(SyntaxKind.IfDirectiveTrivia)))
                blockers.Add(BlockAt("conditional-compilation", originalDocument, directive.SpanStart,
                    "A changed document compiles differently under other preprocessor symbols, which this configuration cannot verify."));
            if (!await RendersAsVerifiedAsync(candidateDocument, cancellationToken))
                blockers.Add(BlockAt("rendering", originalDocument, 0,
                    "Candidate document text must parse back to the verified syntax tree; a directive beside an edited list can move."));
            if (await FirstChangedDefaultAsync(originalDocument, candidateDocument, cancellationToken)
                is { } changedDefault)
                blockers.Add(BlockAt("compiler-defaults", originalDocument, changedDefault,
                    "Candidate document must preserve compiler-supplied invocation and object-creation argument values."));
            if (await FirstChangedGeneratedInvocationAsync(originalDocument, candidateDocument, cancellationToken)
                is { } changedInvocation)
                blockers.Add(BlockAt("compiler-invocations", originalDocument, changedInvocation,
                    "Candidate document must preserve bound compiler-generated invocations and their arguments."));
            foreach (var (code, start) in await HiddenCallerInformationAsync(originalDocument, cancellationToken))
                blockers.Add(BlockAt(code, originalDocument, start, code == "compiler-pattern"
                    ? "Candidate document cannot prove unchanged caller information for a list or slice pattern whose indexer takes it: Roslyn does not expose those compiler-supplied values."
                    : "Candidate document cannot prove unchanged caller information for a collection whose Add or spread enumeration methods take it: Roslyn does not expose those compiler-supplied values."));
        }
        if (blockers.Count != 0)
            return ([], blockers);
        foreach (var creation in _creations)
        {
            var callerDocument = candidate.GetDocument(creation.Document.Id)!;
            var callerRoot = (await callerDocument.GetSyntaxRootAsync(cancellationToken))!;
            var callerModel = (await callerDocument.GetSemanticModelAsync(cancellationToken))!;
            var node = callerRoot.GetAnnotatedNodes(creation.Annotation).Single();
            var operation = callerModel.GetOperation(node, cancellationToken) as IObjectCreationOperation;
            var originalConstructor = rebound.Single(pair => SameSymbol(pair.Original.Symbol, creation.Operation.Constructor));
            if (operation is null || !SameSymbol(operation.Constructor, originalConstructor.Symbol)
                || operation.Arguments.Length != creation.Operation.Arguments.Length + 1
                || !creation.Operation.Arguments.Zip(operation.Arguments).All(pair =>
                    StaticDependencyMappingSemantics.SameArgumentBinding(pair.First, pair.Second))
                || operation.Arguments[^1] is not
                {
                    Parameter: { } destination, InConversion.IsIdentity: true,
                    Value: IParameterReferenceOperation supplied
                }
                || destination.Ordinal != originalConstructor.Symbol.Parameters.Length - 1
                || !SameSymbol(supplied.Parameter, creation.Parameter))
                blockers.Add(BlockAt("caller-binding", creation.Document, creation.Node.SpanStart,
                    "Candidate creation must preserve original ordered bindings and pass exactly the declared caller parameter."));
            changes.Add(Change(StaticDependencyClosureChangeKind.ConstructionArgument, creation.Document, creation.Node,
                originalConstructor.Original.Symbol.GetDocumentationCommentId(),
                originalConstructor.Symbol.GetDocumentationCommentId()!,
                "Append the declared caller parameter after all original argument evaluations."));
        }
        return blockers.Count == 0 ? (changes, blockers) : ([], blockers);
    }

    private static bool TargetsReaderStorage(IOperation target, IFieldSymbol reader) =>
        target is IFieldReferenceOperation field
            ? SameSymbol(field.Field, reader)
            : target is IParenthesizedOperation or IConversionOperation or ITupleOperation
                && target.ChildOperations.Any(child => TargetsReaderStorage(child, reader));

    // Returns the original offset of the first invocation whose compiler-supplied arguments differ.
    private int? FirstChangedBodyInvocation(BlockSyntax original, SemanticModel originalModel,
        BlockSyntax candidate, SemanticModel candidateModel, bool addedFirstStatement,
        CancellationToken cancellationToken)
    {
        var before = original.DescendantNodes().OfType<InvocationExpressionSyntax>().ToArray();
        var after = candidate.Statements.Skip(addedFirstStatement ? 1 : 0)
            .SelectMany(statement => statement.DescendantNodesAndSelf().OfType<InvocationExpressionSyntax>()).ToArray();
        return FirstDifference(before, after, (first, second) =>
        {
            var originalOperation = originalModel.GetOperation(first, cancellationToken);
            var candidateOperation = candidateModel.GetOperation(second, cancellationToken);
            if (originalOperation is INameOfOperation originalNameOf
                && candidateOperation is INameOfOperation candidateNameOf)
                return originalNameOf.Syntax.ToFullString() == candidateNameOf.Syntax.ToFullString()
                    && originalNameOf.ConstantValue.HasValue == candidateNameOf.ConstantValue.HasValue
                    && Equals(originalNameOf.ConstantValue.Value, candidateNameOf.ConstantValue.Value);
            var originalCall = originalOperation as IInvocationOperation;
            var candidateCall = candidateOperation as IInvocationOperation;
            if (originalOperation is IFunctionPointerInvocationOperation originalPointer
                && candidateOperation is IFunctionPointerInvocationOperation candidatePointer)
                return first.Expression.ToFullString() == second.Expression.ToFullString()
                    && originalPointer.Target.Kind == candidatePointer.Target.Kind
                    && StaticDependencyMappingSemantics.TypeIdentity(originalPointer.Target.Type)
                        == StaticDependencyMappingSemantics.TypeIdentity(candidatePointer.Target.Type)
                    && SameOuterArgumentShape(first, second, originalModel, candidateModel,
                        cancellationToken)
                    && originalPointer.Arguments.Length == candidatePointer.Arguments.Length
                    && originalPointer.Arguments.Zip(candidatePointer.Arguments).All(arguments =>
                        StaticDependencyMappingSemantics.SameArgumentBinding(arguments.First, arguments.Second,
                            compareSyntax: false, compareValueBinding: false));
            if (originalOperation is IDynamicInvocationOperation originalDynamic
                && candidateOperation is IDynamicInvocationOperation candidateDynamic)
                return SameOuterExpression(first.Expression, second.Expression, originalModel,
                        candidateModel, cancellationToken)
                    && originalDynamic.Operation.Kind == candidateDynamic.Operation.Kind
                    && StaticDependencyMappingSemantics.TypeIdentity(originalDynamic.Operation.Type)
                        == StaticDependencyMappingSemantics.TypeIdentity(candidateDynamic.Operation.Type)
                    && (originalDynamic.Operation is not IDynamicMemberReferenceOperation originalMember
                        || candidateDynamic.Operation is IDynamicMemberReferenceOperation candidateMember
                        && originalMember.MemberName == candidateMember.MemberName
                        && originalMember.Instance?.Kind == candidateMember.Instance?.Kind
                        && StaticDependencyMappingSemantics.TypeIdentity(originalMember.Instance?.Type)
                            == StaticDependencyMappingSemantics.TypeIdentity(candidateMember.Instance?.Type)
                        && originalMember.TypeArguments.Select(StaticDependencyMappingSemantics.TypeIdentity)
                            .SequenceEqual(candidateMember.TypeArguments.Select(StaticDependencyMappingSemantics.TypeIdentity)))
                    && SameOuterArgumentShape(first, second, originalModel, candidateModel,
                        cancellationToken)
                    && originalDynamic.Arguments.Length == candidateDynamic.Arguments.Length
                    && originalDynamic.Arguments.Zip(candidateDynamic.Arguments).All(arguments =>
                        arguments.First.Kind == arguments.Second.Kind
                        && StaticDependencyMappingSemantics.TypeIdentity(arguments.First.Type)
                            == StaticDependencyMappingSemantics.TypeIdentity(arguments.Second.Type));
            // __arglist(...) parses as an invocation but only packs arguments for the enclosing
            // call, so it has no bound operation and no compiler-supplied value of its own.
            if (first.Expression.IsKind(SyntaxKind.ArgListExpression) && second.Expression.IsKind(SyntaxKind.ArgListExpression))
                return SameOuterArgumentShape(first, second, originalModel, candidateModel, cancellationToken)
                    && first.ArgumentList.Arguments.Zip(second.ArgumentList.Arguments).All(pair =>
                        StaticDependencyMappingSemantics.TypeIdentity(originalModel.GetTypeInfo(pair.First.Expression, cancellationToken).Type)
                            == StaticDependencyMappingSemantics.TypeIdentity(candidateModel.GetTypeInfo(pair.Second.Expression, cancellationToken).Type));
            if (originalCall is null || candidateCall is null)
                return false;
            var originalArguments = originalCall.Arguments.Where(argument => argument.IsImplicit).ToArray();
            var candidateArguments = candidateCall.Arguments.Where(argument => argument.IsImplicit).ToArray();
            return SameOuterExpression(first, second, originalModel, candidateModel,
                    cancellationToken)
                && originalArguments.Length == candidateArguments.Length
                && originalArguments.Zip(candidateArguments).All(arguments =>
                    SameImplicitBodyArgument(arguments.First, arguments.Second));
        }, call => call.SpanStart, original.SpanStart);
    }

    // A compiler-supplied default value must bind exactly. Every other implicit argument wraps
    // user-written syntax that SameOuterExpression has already aligned: a params array or
    // collection, or the receiver of a reduced extension call. Those may hold the selected call.
    private bool SameImplicitBodyArgument(IArgumentOperation original, IArgumentOperation candidate) =>
        original.ArgumentKind == ArgumentKind.DefaultValue
            ? StaticDependencyMappingSemantics.SameArgumentBinding(original, candidate, compareSyntax: false)
            : StaticDependencyMappingSemantics.SameArgumentBinding(original, candidate,
                compareSyntax: false, compareValueBinding: false)
                && StaticDependencyMappingSemantics.SameValueBinding(original.Value, candidate.Value,
                    SameSelectedCall);

    private bool SameSelectedCall(IOperation original, IOperation candidate) =>
        original is IInvocationOperation source && candidate is IInvocationOperation mapped
        && _selectedCallAnnotations.Any(annotation => mapped.Syntax.HasAnnotation(annotation))
        && StaticDependencyMappingSemantics.Matches(source.TargetMethod, _request.Mapping.Source)
        && StaticDependencyMappingSemantics.Matches(mapped.TargetMethod, _request.Mapping.Target)
        && source.Arguments.Length == mapped.Arguments.Length
        && source.Arguments.Zip(mapped.Arguments).All(pair =>
            StaticDependencyMappingSemantics.SameArgumentBinding(pair.First, pair.Second));

    private bool SameOuterArgumentShape(InvocationExpressionSyntax original, InvocationExpressionSyntax candidate,
        SemanticModel originalModel, SemanticModel candidateModel, CancellationToken cancellationToken) =>
        original.ArgumentList.Arguments.Count == candidate.ArgumentList.Arguments.Count
        && original.ArgumentList.Arguments.Zip(candidate.ArgumentList.Arguments).All(pair =>
            pair.First.NameColon?.Name.Identifier.ValueText == pair.Second.NameColon?.Name.Identifier.ValueText
            && pair.First.RefKindKeyword.IsKind(pair.Second.RefKindKeyword.Kind())
            && SameOuterExpression(pair.First.Expression, pair.Second.Expression, originalModel,
                candidateModel, cancellationToken));

    private bool SameOuterExpression(SyntaxNode original, SyntaxNode candidate, SemanticModel originalModel,
        SemanticModel candidateModel, CancellationToken cancellationToken)
    {
        if (candidate is InvocationExpressionSyntax selected
            && _selectedCallAnnotations.Any(annotation => selected.HasAnnotation(annotation)))
        {
            return original is InvocationExpressionSyntax source
                && originalModel.GetOperation(source, cancellationToken) is IInvocationOperation sourceCall
                && candidateModel.GetOperation(selected, cancellationToken) is IInvocationOperation mappedCall
                && StaticDependencyMappingSemantics.Matches(sourceCall.TargetMethod, _request.Mapping.Source)
                && StaticDependencyMappingSemantics.Matches(mappedCall.TargetMethod, _request.Mapping.Target)
                && sourceCall.Arguments.Length == mappedCall.Arguments.Length
                && sourceCall.Arguments.Zip(mappedCall.Arguments).All(pair =>
                    StaticDependencyMappingSemantics.SameArgumentBinding(pair.First, pair.Second));
        }

        if (original.RawKind != candidate.RawKind)
            return false;
        var before = original.ChildNodesAndTokens();
        var after = candidate.ChildNodesAndTokens();
        return before.Count == after.Count && before.Zip(after).All(pair =>
            pair.First.IsNode == pair.Second.IsNode
            && (pair.First.IsNode
                ? SameOuterExpression(pair.First.AsNode()!, pair.Second.AsNode()!, originalModel,
                    candidateModel, cancellationToken)
                : pair.First.AsToken().ToFullString() == pair.Second.AsToken().ToFullString()));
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
    private static int? FirstDifference<T>(IReadOnlyList<T> before, IReadOnlyList<T> after, Func<T, T, bool> same,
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

    private bool HasUniquePath(Document document) => document.FilePath is { } path && Path.IsPathFullyQualified(path)
        && _preparation.Original.Projects.SelectMany(project => project.Documents).Count(item => item.FilePath == path) == 1;

    private StaticDependencySite Block(string code, string message) =>
        StaticDependencyPreparation.CreateBlocker(_request.Selection, code, message);

    private StaticDependencySite BlockAt(string code, Document document, int spanStart, string message) =>
        Block($"{code}:{document.FilePath}:{spanStart}", message);

    private static StaticDependencyClosureChange Change(StaticDependencyClosureChangeKind kind, Document document,
        SyntaxNode node, string? originalId, string candidateId, string detail) => new(
        $"closure:{kind}:{document.FilePath}:{node.SpanStart}", kind, document.Project.FilePath!, document.FilePath!,
        node.SpanStart, node.Span.Length, originalId, candidateId, detail);

    internal static bool SameSymbol(ISymbol? before, ISymbol? after) => before is not null && after is not null
        && before.Kind == after.Kind && before.MetadataName == after.MetadataName
        && (before is ITypeSymbol leftType && after is ITypeSymbol rightType
            ? StaticDependencyMappingSemantics.TypeIdentity(leftType) == StaticDependencyMappingSemantics.TypeIdentity(rightType)
            : before.GetDocumentationCommentId() == after.GetDocumentationCommentId())
        && before.ContainingAssembly?.Identity.ToString() == after.ContainingAssembly?.Identity.ToString()
        && (before is not IMethodSymbol method || after is IMethodSymbol changedMethod
            && method.Parameters.Length == changedMethod.Parameters.Length
            && method.Parameters.Zip(changedMethod.Parameters).All(pair =>
                pair.First.RefKind == pair.Second.RefKind && SameSymbol(pair.First.Type, pair.Second.Type)))
        && (before is not IParameterSymbol parameter || after is IParameterSymbol changed
            && parameter.Ordinal == changed.Ordinal && SameSymbol(parameter.ContainingSymbol, changed.ContainingSymbol));

    private static string Escape(string name) => SyntaxFacts.GetKeywordKind(name) != SyntaxKind.None
        || SyntaxFacts.GetContextualKeywordKind(name) != SyntaxKind.None ? "@" + name : name;

    private static bool IsUsableName(string name) =>
        SyntaxFacts.IsValidIdentifier(name) && SyntaxFacts.GetKeywordKind(name) == SyntaxKind.None;

    // Reflection can reach a constructor without a source creation to rewire. A boundary is a
    // runtime activator, any name that denotes a System.Reflection object (such as Type.Assembly,
    // which other code can scan), or a reflection member that yields more than descriptive data.
    // Applying a reflection attribute, or reading a type's name, reaches nothing.
    private static bool IsReflectionBoundary(ISymbol symbol) => symbol switch
    {
        IMethodSymbol { MethodKind: MethodKind.Constructor } constructor =>
            constructor.ContainingType.ToDisplayString() == "System.Runtime.CompilerServices.UnsafeAccessorTypeAttribute",
        IMethodSymbol method => IsReflectionType(method.ContainingType) || IsRuntimeActivator(method)
            || YieldsReflection(method.ReturnType),
        IPropertySymbol property => YieldsReflection(property.Type) || !IsDescriptive(property.Type)
            && (IsReflectionType(property.ContainingType) || property.ContainingType.ToDisplayString() == "System.Type"),
        // No framework reflection type has a public field of another non-descriptive type.
        IFieldSymbol field => YieldsReflection(field.Type),
        IEventSymbol member => IsReflectionType(member.ContainingType),
        ILocalSymbol local => YieldsReflection(local.Type),
        IParameterSymbol parameter => YieldsReflection(parameter.Type),
        _ => false
    };

    private static bool IsRuntimeActivator(IMethodSymbol method) => method.ContainingType?.ToDisplayString() switch
    {
        "System.Activator" or "System.Type" or "System.Runtime.Serialization.FormatterServices"
            or "System.Runtime.CompilerServices.RuntimeHelpers"
            or "Microsoft.Extensions.DependencyInjection.ActivatorUtilities"
            // The runtime binder builds call sites that bind members by name when they run.
            or "Microsoft.CSharp.RuntimeBinder.Binder" => true,
        // Factories such as Property(expression, "Assembly") bind a member by name when the tree
        // is built, so a compiled tree can reach anything reflection reaches.
        "System.Linq.Expressions.Expression" => method.Name == "New" || method.Parameters.Any(parameter =>
            parameter.Type.SpecialType == SpecialType.System_String
            && parameter.Name.EndsWith("Name", StringComparison.Ordinal)),
        "System.AppDomain" => method.Name.StartsWith("CreateInstance", StringComparison.Ordinal),
        _ => false
    };

    // A member of a dynamic receiver binds at run time to whatever the receiver holds, so it is
    // refused when any instance member that is a reflection boundary carries its name. Object's
    // own members are left out: a late-bound ToString or GetType reaches nothing by itself.
    private static bool IsLateBoundReflection(SimpleNameSyntax name, SemanticModel model,
        Dictionary<ProjectId, HashSet<string>> known, ProjectId project, CancellationToken cancellationToken)
    {
        ExpressionSyntax? member = name.Parent switch
        {
            MemberAccessExpressionSyntax access when access.Name == name => access,
            MemberBindingExpressionSyntax binding when binding.Name == name => binding,
            _ => null
        };
        if (member is null || model.GetOperation(member, cancellationToken) is not IDynamicMemberReferenceOperation
            {
                Instance.Type.TypeKind: TypeKind.Dynamic
            })
            return false;
        if (!known.TryGetValue(project, out var names))
            known[project] = names = ReflectionMemberNames(model.Compilation, cancellationToken);
        return names.Contains(name.Identifier.ValueText);
    }

    private static HashSet<string> ReflectionMemberNames(Compilation compilation, CancellationToken cancellationToken)
    {
        var excluded = compilation.GetSpecialType(SpecialType.System_Object).GetMembers()
            .Select(member => member.Name).ToHashSet(StringComparer.Ordinal);
        var names = new HashSet<string>(StringComparer.Ordinal);
        var namespaces = new Stack<INamespaceSymbol>([compilation.GlobalNamespace]);
        var types = new Stack<INamedTypeSymbol>();
        while (namespaces.TryPop(out var current))
        {
            cancellationToken.ThrowIfCancellationRequested();
            foreach (var nested in current.GetNamespaceMembers())
                namespaces.Push(nested);
            foreach (var type in current.GetTypeMembers())
                types.Push(type);
        }
        while (types.TryPop(out var type))
        {
            foreach (var nested in type.GetTypeMembers())
                types.Push(nested);
            foreach (var member in type.GetMembers())
            {
                if (!member.IsStatic && !excluded.Contains(member.Name) && IsReflectionBoundary(member))
                    names.Add(member.Name);
            }
        }
        return names;
    }

    // Disabled text is not parsed, so it is lexed here. An identifier that names the consumer counts,
    // and so does a string that contains its name, as a by-name activation would. An active alias
    // of the consumer is already a refused type use.
    private static bool NamesConsumer(SyntaxTrivia trivia, string name) =>
        SyntaxFactory.ParseTokens(trivia.ToString()).Any(token => token.IsKind(SyntaxKind.IdentifierToken)
            ? token.ValueText == name
            : token.Kind() is SyntaxKind.StringLiteralToken or SyntaxKind.Utf8StringLiteralToken
                or SyntaxKind.SingleLineRawStringLiteralToken or SyntaxKind.MultiLineRawStringLiteralToken
                or SyntaxKind.Utf8SingleLineRawStringLiteralToken or SyntaxKind.Utf8MultiLineRawStringLiteralToken
                or SyntaxKind.InterpolatedStringToken or SyntaxKind.InterpolatedStringTextToken
            && token.Text.Contains(name, StringComparison.Ordinal));

    private static bool IsReflectionType(INamedTypeSymbol? type) => type is not null
        && type.ContainingNamespace.ToDisplayString().StartsWith("System.Reflection", StringComparison.Ordinal);

    private static bool YieldsReflection(ITypeSymbol type) => type switch
    {
        IArrayTypeSymbol array => YieldsReflection(array.ElementType),
        INamedTypeSymbol named => !IsDescriptive(named) && IsReflectionType(named) || named.TypeArguments.Any(YieldsReflection),
        _ => false
    };

    private static bool IsDescriptive(ITypeSymbol type) => type.TypeKind == TypeKind.Enum
        || type.SpecialType is >= SpecialType.System_Boolean and <= SpecialType.System_String;

    private sealed record Creation(Document Document, ObjectCreationExpressionSyntax Node,
        IObjectCreationOperation Operation, IParameterSymbol Parameter, SyntaxAnnotation Annotation);

    private sealed record Constructor(Document Document, ConstructorDeclarationSyntax Syntax,
        IMethodSymbol Symbol, IMethodSymbol? Target, SyntaxAnnotation Annotation);
}
