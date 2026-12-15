using System.Collections.Immutable;
using System.Reflection;
using System.Runtime.Loader;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;
using Microsoft.CodeAnalysis.Text;
using RoslynTools.Core;
using RoslynTools.Services;
using RoslynTools.Tests.Infrastructure;
using Shouldly;

namespace RoslynTools.Tests.Mutation;

public sealed class StaticDependencyMappingIntroductionConstructorChainTests
{
    private const string ProjectName = StaticDependencyReuseFixture.ProjectName;
    private const string ConsumerId = StaticDependencyReuseFixture.ConsumerId;
    private const string SourceId = StaticDependencyReuseFixture.SourceId;
    private const string TargetId = StaticDependencyReuseFixture.TargetId;
    private const string RootId = "M:Fixture.Consumer.#ctor(System.Int32,System.String)";
    private const string ForwardId = "M:Fixture.Consumer.#ctor(System.String)";
    private const string EmptyId = "M:Fixture.Consumer.#ctor";
    private const string UncalledId = "M:Fixture.Consumer.#ctor(System.Boolean)";
    private static readonly string[] OriginalConstructorIds = [RootId, ForwardId, EmptyId, UncalledId];
    private static readonly string[] ChangedDocumentNames = ["Callers.cs", "Consumer.cs", "Consumer.Entry.cs", "Consumer.Forward.cs"];
    private static readonly string[] CandidateCallerTargets =
    [
        "M:Fixture.Consumer.#ctor(System.Int32,System.String,Fixture.IReader)",
        "M:Fixture.Consumer.#ctor(System.String,Fixture.IReader)",
        "M:Fixture.Consumer.#ctor(Fixture.IReader)"
    ];
    private static readonly string[] CallerReaderNames = ["input", "alternate", "supplied"];
    private static readonly string[] OverloadDocumentNames = ["Consumer.A.cs", "Consumer.Z.cs"];
    private static readonly (string OldType, string ReplacementType)[] OverloadCorruptions =
    [
        ("int[]", "long[]"),
        ("System.Collections.Generic.List<int>", "System.Collections.Generic.List<long>")
    ];
    private static readonly string[] AliasedParameterTypes =
    [
        "Left::Shared.Token",
        "Left::Shared.Token[]",
        "System.Collections.Generic.List<Left::Shared.Token>"
    ];
    private static readonly (string CaseName, string[] Kinds)[] RefusalCases =
    [
        ("multiple-roots", ["introduction.constructors"]),
        ("static-constructor", ["introduction.constructors"]),
        ("explicit-base", ["introduction.constructor-shape"]),
        ("expression-body", ["introduction.constructor-shape"]),
        ("optional", ["introduction.constructor-shape"]),
        ("params", ["introduction.constructor-shape"]),
        ("ref", ["introduction.constructor-shape"]),
        ("in", ["introduction.constructor-shape"]),
        ("out", ["introduction.constructor-shape"]),
        ("arglist", ["introduction.constructor-shape"]),
        ("attributed", ["introduction.constructor-shape"]),
        ("partial", ["introduction.constructor-shape"]),
        ("parameter-collision", ["introduction.names"]),
        ("local-collision", ["introduction.names"]),
        ("deferred-capture", ["introduction.implicit-instance-capture"]),
        ("iterator-local-function-capture", ["introduction.implicit-instance-capture"]),
        ("state-machine-capture", ["introduction.state-machine-capture"]),
        ("selected-in-initializer", ["introduction.context"]),
        ("unbound-caller", ["introduction.consumer", "introduction.type-use"]),
        // A this(...) cycle is compiler error CS0768, so acquisition refuses it before the
        // closure's own cycle guard can run.
        ("cycle", ["introduction.acquisition"])
    ];
    private static readonly (string Name, string[] Kinds)[] CorruptionCases =
    [
        ("null-forwarded-reader", ["introduction.forwarding"]),
        ("altered-initializer-argument", ["introduction.forwarding"]),
        ("duplicate-forwarding-assignment", ["introduction.forwarding", "introduction.reader-use"]),
        ("extra-constructor-parameter", ["introduction.wiring"]),
        ("wrong-caller-overload", ["introduction.caller-binding"])
    ];

    internal const string Root = """
        using FileAlias = System.IO.File;
        namespace Fixture;
        internal sealed partial class Consumer
        {
            private readonly int _code;
            private readonly string _initial;
            internal Consumer(int code, string path)
            {
                _code = code;
                _initial = FileAlias.ReadAllText(path: path + "-root");
            }
        }
        """;

    internal const string Forward = """
        namespace Fixture;
        internal sealed partial class Consumer
        {
            internal Consumer(string path) : this(7, path)
            {
                var forwarded = System.IO.File.ReadAllText(path);
                _ = forwarded;
            }
            internal Consumer(bool flag) : this(flag ? "yes" : "no")
            {
            }
        }
        """;

    private const string CallerLineForward = """
        internal sealed partial class Consumer
        {
            internal Consumer(string path) : this(7, AtLine(path))
            {
                var forwarded = System.IO.File.ReadAllText(path);
                _ = forwarded;
            }
            internal Consumer(bool flag) : this(flag ? "yes" : "no")
            {
            }
            private static string AtLine(string path,
                [System.Runtime.CompilerServices.CallerLineNumber] int line = 0) => path + line;
        }
        """;

    internal const string Entry = """
        namespace Fixture;
        internal sealed partial class Consumer
        {
            internal Consumer() : this(path: "zero")
            {
            }
            internal string Read(string path) => _initial + _code + path;
        }
        """;

    internal const string Callers = """
        namespace Fixture;
        internal static class Callers
        {
            internal static string First(int code, IReader input, string path)
            {
                var consumer = new Consumer(code, path: path);
                return consumer.Read(path);
            }
            internal static string Second(IReader alternate, string path)
            {
                var consumer = new Consumer(path: path);
                return consumer.Read(path);
            }
            internal static string Third(IReader supplied)
            {
                var consumer = new Consumer();
                return consumer.Read("zero");
            }
        }
        """;

    private const string OverloadForwarders = """
        namespace Fixture;
        internal sealed partial class Consumer
        {
            internal Consumer() : this(new[] { "zero" })
            {
            }
            internal Consumer(int code) : this(path: code.ToString(), code: code)
            {
            }
        }
        """;

    private const string OverloadTargets = """
        using FileAlias = System.IO.File;
        namespace Fixture;
        internal sealed partial class Consumer
        {
            private readonly string _initial;
            internal Consumer(int[] values) : this(values.Length)
            {
            }
            internal Consumer(string[] values) : this(values.Length)
            {
            }
            internal Consumer(System.Collections.Generic.List<int> values) : this(values.Count)
            {
            }
            internal Consumer(System.Collections.Generic.List<string> values) : this(values.Count)
            {
            }
            internal Consumer(int code, string path)
            {
                _initial = FileAlias.ReadAllText(path);
            }
            internal string Read(string path) => _initial + path;
        }
        """;

    private const string OverloadCallers = """
        namespace Fixture;
        internal static class Callers
        {
            internal static string First(int code, IReader input, string path)
            {
                var consumer = new Consumer(code, path: path);
                return consumer.Read(path);
            }
            internal static string Second(IReader alternate, string path)
            {
                var consumer = new Consumer(new[] { path });
                return consumer.Read(path);
            }
            internal static string Third(IReader supplied)
            {
                var consumer = new Consumer();
                return consumer.Read("zero");
            }
        }
        """;

    [Fact]
    public async Task prepares_forwarding_body_with_nameof_and_unchanged_implicit_argument()
    {
        var variants = new[]
        {
            (Name: "nameof", ForwardSource: Forward.Replace("_ = forwarded;", "_ = nameof(forwarded);",
                StringComparison.Ordinal), HasNameof: true),
            (Name: "optional Echo argument", ForwardSource: Forward
                .Replace("var forwarded = System.IO.File.ReadAllText(path);",
                    "var forwarded = Echo(System.IO.File.ReadAllText(path));", StringComparison.Ordinal)
                .Replace("    internal Consumer(bool flag)",
                    "    private static string Echo(string text, int unchanged = 7) => text;\n    internal Consumer(bool flag)",
                    StringComparison.Ordinal), HasNameof: false)
        };

        foreach (var (name, forwardSource, hasNameof) in variants)
        {
            using var fixture = await CreateAsync(overrides: new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["Consumer.Forward.cs"] = forwardSource
            });
            var original = fixture.Solution;
            await StaticDependencyReuseFixture.AssertCompilesAsync(original);
            var before = await ConstructorAsync(original, "Consumer.Forward.cs", ForwardId);
            var originalCall = before.Syntax.Body!.DescendantNodes().OfType<InvocationExpressionSyntax>()
                .Single(call => call.ToString() == "System.IO.File.ReadAllText(path)");
            before.Model.GetOperation(originalCall).ShouldBeAssignableTo<IInvocationOperation>()!
                .TargetMethod.GetDocumentationCommentId().ShouldBe(SourceId);
            if (hasNameof)
            {
                var nameOf = before.Syntax.Body.DescendantNodes().OfType<InvocationExpressionSyntax>()
                    .Single(call => call.Expression.ToString() == "nameof");
                before.Model.GetOperation(nameOf).ShouldBeAssignableTo<INameOfOperation>()!
                    .ConstantValue.Value.ShouldBe("forwarded");
            }
            else
            {
                var echo = before.Syntax.Body.DescendantNodes().OfType<InvocationExpressionSyntax>()
                    .Single(call => call.Expression.ToString() == "Echo");
                var implicitArgument = before.Model.GetOperation(echo).ShouldBeAssignableTo<IInvocationOperation>()!
                    .Arguments.Single(argument => argument.IsImplicit);
                implicitArgument.Parameter.ShouldNotBeNull().Name.ShouldBe("unchanged");
                implicitArgument.Value.ConstantValue.Value.ShouldBe(7);
            }

            var plan = await new StaticDependencyIntroductionService().PrepareAsync(original, fixture.Request);

            plan.Status.ShouldBe(StaticDependencyPlanStatus.Prepared, name);
            var candidate = plan.Changes.ChangedSolution.ShouldNotBeNull();
            await StaticDependencyReuseFixture.AssertCompilesAsync(candidate);
            var after = await ConstructorAsync(candidate, "Consumer.Forward.cs",
                "M:Fixture.Consumer.#ctor(System.String,Fixture.IReader)");
            var mappedCall = after.Syntax.Body!.DescendantNodes().OfType<InvocationExpressionSyntax>()
                .Single(call => call.ToString() == "this._reader.ReadAllText(path)");
            after.Model.GetOperation(mappedCall).ShouldBeAssignableTo<IInvocationOperation>()!
                .TargetMethod.GetDocumentationCommentId().ShouldBe(TargetId);
            if (hasNameof)
            {
                var nameOf = after.Syntax.Body.DescendantNodes().OfType<InvocationExpressionSyntax>()
                    .Single(call => call.Expression.ToString() == "nameof");
                after.Model.GetOperation(nameOf).ShouldBeAssignableTo<INameOfOperation>()!
                    .ConstantValue.Value.ShouldBe("forwarded");
            }
            else
            {
                var echo = after.Syntax.Body.DescendantNodes().OfType<InvocationExpressionSyntax>()
                    .Single(call => call.Expression.ToString() == "Echo");
                var implicitArgument = after.Model.GetOperation(echo).ShouldBeAssignableTo<IInvocationOperation>()!
                    .Arguments.Single(argument => argument.IsImplicit);
                implicitArgument.Parameter.ShouldNotBeNull().Name.ShouldBe("unchanged");
                implicitArgument.Value.ConstantValue.Value.ShouldBe(7);
            }
            await fixture.AssertUntouchedAsync();
        }
    }

    [Fact]
    public async Task distinguishes_reader_storage_from_index_reads_and_typed_reference_escapes()
    {
        var indexedForward = Forward
            .Replace("var forwarded = System.IO.File.ReadAllText(path);",
                "var forwarded = new int[1];", StringComparison.Ordinal)
            .Replace("_ = forwarded;",
                "forwarded[System.IO.File.ReadAllText(path).Length % forwarded.Length] = 1;",
                StringComparison.Ordinal);
        using (var fixture = await CreateAsync(overrides: new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["Consumer.Forward.cs"] = indexedForward
        }))
        {
            var original = fixture.Solution;
            await StaticDependencyReuseFixture.AssertCompilesAsync(original);
            var before = await ConstructorAsync(original, "Consumer.Forward.cs", ForwardId);
            var oldAssignment = before.Syntax.Body!.Statements[1].ShouldBeOfType<ExpressionStatementSyntax>()
                .Expression.ShouldBeOfType<AssignmentExpressionSyntax>();
            var oldElement = oldAssignment.Left.ShouldBeOfType<ElementAccessExpressionSyntax>();
            var oldCall = oldElement.ArgumentList.Arguments.ShouldHaveSingleItem().Expression
                .DescendantNodesAndSelf().OfType<InvocationExpressionSyntax>().ShouldHaveSingleItem();
            oldCall.ToString().ShouldBe("System.IO.File.ReadAllText(path)");
            before.Model.GetOperation(oldCall).ShouldBeAssignableTo<IInvocationOperation>()!
                .TargetMethod.GetDocumentationCommentId().ShouldBe(SourceId);

            var plan = await new StaticDependencyIntroductionService().PrepareAsync(original, fixture.Request);

            plan.Status.ShouldBe(StaticDependencyPlanStatus.Prepared,
                "the reader call computes an array index; only the array element is assigned");
            var candidate = plan.Changes.ChangedSolution.ShouldNotBeNull();
            await StaticDependencyReuseFixture.AssertCompilesAsync(candidate);
            var after = await ConstructorAsync(candidate, "Consumer.Forward.cs",
                "M:Fixture.Consumer.#ctor(System.String,Fixture.IReader)");
            var newAssignment = after.Syntax.Body!.Statements[1].ShouldBeOfType<ExpressionStatementSyntax>()
                .Expression.ShouldBeOfType<AssignmentExpressionSyntax>();
            var newElement = newAssignment.Left.ShouldBeOfType<ElementAccessExpressionSyntax>();
            var newCall = newElement.ArgumentList.Arguments.ShouldHaveSingleItem().Expression
                .DescendantNodesAndSelf().OfType<InvocationExpressionSyntax>().ShouldHaveSingleItem();
            newCall.ToString().ShouldBe("this._reader.ReadAllText(path)");
            after.Model.GetOperation(newCall).ShouldBeAssignableTo<IInvocationOperation>()!
                .TargetMethod.GetDocumentationCommentId().ShouldBe(TargetId);
            await fixture.AssertUntouchedAsync();
        }

        var typedReferenceForward = Forward.Replace("    internal Consumer(bool flag)",
            "    private static string Clear(System.TypedReference reference)\n" +
            "    {\n" +
            "        __refvalue(reference, IReader) = null;\n" +
            "        return \"\";\n" +
            "    }\n" +
            "    internal Consumer(bool flag)", StringComparison.Ordinal);
        using (var fixture = await CreateAsync(overrides: new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["Consumer.Forward.cs"] = typedReferenceForward
        }))
        {
            var original = fixture.Solution;
            var compilation = await StaticDependencyReuseFixture.AssertCompilesAsync(original);
            var acquired = await StaticDependencyPreparation.AcquireAsync(original, fixture.Request.Selection,
                fixture.Request.ExpectedSourceFingerprint, CancellationToken.None);
            acquired.Blockers.ShouldBeEmpty();
            var receiver = compilation.GetTypeByMetadataName("Fixture.IReader").ShouldNotBeNull();
            var parameters = fixture.Request.Callers.Select(binding =>
                DocumentationCommentId.GetSymbolsForDeclarationId(binding.MethodDocumentationId, compilation)
                    .OfType<IMethodSymbol>().ShouldHaveSingleItem().Parameters[binding.ParameterOrdinal]).ToArray();
            var closure = new StaticDependencyIntroductionClosure(acquired.Preparation.ShouldNotBeNull(), fixture.Request, receiver);
            (await closure.AnalyzeAsync(parameters, CancellationToken.None)).ShouldBeEmpty();
            var introduced = await closure.IntroduceAsync(original, CancellationToken.None);
            await StaticDependencyReuseFixture.AssertCompilesAsync(introduced);
            (await closure.VerifyAsync(introduced, CancellationToken.None)).Blockers.ShouldBeEmpty();

            var document = StaticDependencyReuseFixture.Document(introduced, "Consumer.Forward.cs");
            var root = (await document.GetSyntaxRootAsync()).ShouldNotBeNull();
            var constructor = root.DescendantNodes().OfType<ConstructorDeclarationSyntax>()
                .Single(node => node.ParameterList.Parameters[0].Type!.ToString() == "string");
            var body = constructor.Body.ShouldNotBeNull();
            // Each escape replaces the call-free second statement, so the statement count and the
            // body's invocations still match and only the reader-storage checks can refuse it.
            body.Statements.Count.ShouldBe(2);
            var escape = SyntaxFactory.ParseStatement("var escaped = __makeref(this._reader);").WithTriviaFrom(body.Statements[1]);
            var corrupted = introduced.WithDocumentSyntaxRoot(document.Id,
                root.ReplaceNode(constructor, constructor.WithBody(body.WithStatements(
                    body.Statements.Replace(body.Statements[1], escape)))));
            await StaticDependencyReuseFixture.AssertCompilesAsync(corrupted);

            var result = await closure.VerifyAsync(corrupted, CancellationToken.None);

            ShouldBlockWith(result.Blockers, ["introduction.forwarding", "introduction.reader-use"], "__makeref exposes reader storage without a ref parameter");
            result.Blockers.ShouldAllBe(blocker => blocker.Disposition == StaticDependencySiteDisposition.Blocked);
            result.Changes.ShouldBeEmpty("reader storage escapes must expose zero changes");

            var refLocal = SyntaxFactory.ParseStatement("ref var escaped = ref this._reader;").WithTriviaFrom(body.Statements[1]);
            var refCorrupted = introduced.WithDocumentSyntaxRoot(document.Id,
                root.ReplaceNode(constructor, constructor.WithBody(body.WithStatements(
                    body.Statements.Replace(body.Statements[1], refLocal)))));
            await StaticDependencyReuseFixture.AssertCompilesAsync(refCorrupted);
            var refResult = await closure.VerifyAsync(refCorrupted, CancellationToken.None);
            ShouldBlockWith(refResult.Blockers, ["introduction.forwarding", "introduction.reader-use"], "a ref local exposes the introduced reader field");
            refResult.Changes.ShouldBeEmpty("a ref local escape cannot expose partial edits");
            await fixture.AssertUntouchedAsync();
        }
    }

    [Fact]
    public async Task prepares_forwarding_body_when_mapped_result_is_passed_by_in()
    {
        var forward = Forward
            .Replace("var forwarded = System.IO.File.ReadAllText(path);",
                "var forwarded = Echo(System.IO.File.ReadAllText(path));", StringComparison.Ordinal)
            .Replace("    internal Consumer(bool flag)",
                "    private static string Echo(in string text) => text;\n    internal Consumer(bool flag)",
                StringComparison.Ordinal);
        using var fixture = await CreateAsync(overrides: new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["Consumer.Forward.cs"] = forward
        });
        var original = fixture.Solution;
        var before = await ConstructorAsync(original, "Consumer.Forward.cs", ForwardId);
        var forwarded = before.Syntax.Body!.Statements[0].ShouldBeOfType<LocalDeclarationStatementSyntax>()
            .Declaration.Variables.ShouldHaveSingleItem();
        forwarded.Identifier.ValueText.ShouldBe("forwarded");
        var echoSyntax = before.Syntax.Body!.DescendantNodes().OfType<InvocationExpressionSyntax>()
            .Single(call => call.Expression.ToString() == "Echo");
        forwarded.Initializer.ShouldNotBeNull().Value.ShouldBeSameAs(echoSyntax);
        var sourceSyntax = echoSyntax.ArgumentList.Arguments.ShouldHaveSingleItem().Expression
            .ShouldBeOfType<InvocationExpressionSyntax>();
        sourceSyntax.ToString().ShouldBe("System.IO.File.ReadAllText(path)");
        var echoOperation = before.Model.GetOperation(echoSyntax).ShouldBeAssignableTo<IInvocationOperation>()!;
        echoOperation.TargetMethod.IsStatic.ShouldBeTrue();
        echoOperation.TargetMethod.ReturnType.SpecialType.ShouldBe(SpecialType.System_String);
        echoOperation.TargetMethod.Parameters.ShouldHaveSingleItem().RefKind.ShouldBe(RefKind.In);
        echoOperation.Arguments.ShouldHaveSingleItem().Value.ShouldBeAssignableTo<IInvocationOperation>()!
            .TargetMethod.GetDocumentationCommentId().ShouldBe(SourceId);

        var plan = await new StaticDependencyIntroductionService().PrepareAsync(original, fixture.Request);

        plan.Status.ShouldBe(StaticDependencyPlanStatus.Prepared);
        var candidate = plan.Changes.ChangedSolution.ShouldNotBeNull();
        await StaticDependencyReuseFixture.AssertCompilesAsync(candidate);
        var after = await ConstructorAsync(candidate, "Consumer.Forward.cs",
            "M:Fixture.Consumer.#ctor(System.String,Fixture.IReader)");
        var candidateEcho = after.Syntax.Body!.DescendantNodes().OfType<InvocationExpressionSyntax>()
            .Single(call => call.Expression.ToString() == "Echo");
        var mappedSyntax = candidateEcho.ArgumentList.Arguments.ShouldHaveSingleItem().Expression
            .ShouldBeOfType<InvocationExpressionSyntax>();
        mappedSyntax.ToString().ShouldBe("this._reader.ReadAllText(path)");
        var candidateEchoOperation = after.Model.GetOperation(candidateEcho).ShouldBeAssignableTo<IInvocationOperation>()!;
        candidateEchoOperation.TargetMethod.Parameters.ShouldHaveSingleItem().RefKind.ShouldBe(RefKind.In);
        candidateEchoOperation.Arguments.ShouldHaveSingleItem().Value.ShouldBeAssignableTo<IInvocationOperation>()!
            .TargetMethod.GetDocumentationCommentId().ShouldBe(TargetId);
        await fixture.AssertUntouchedAsync();
    }

    [Fact]
    public async Task prepares_forwarding_chains_with_contextual_keyword_reader_name()
    {
        using var fixture = await CreateAsync();
        var original = fixture.Solution;
        var request = fixture.Request with { PreferredParameterName = "async" };

        var plan = await new StaticDependencyIntroductionService().PrepareAsync(original, request);

        plan.Status.ShouldBe(StaticDependencyPlanStatus.Prepared,
            "a contextual keyword reader name must not leave the constructor chain Blocked");
        var candidate = plan.Changes.ChangedSolution.ShouldNotBeNull();
        await StaticDependencyReuseFixture.AssertCompilesAsync(candidate);

        var root = await ConstructorAsync(candidate, "Consumer.cs",
            "M:Fixture.Consumer.#ctor(System.Int32,System.String,Fixture.IReader)");
        var assignment = root.Model.GetOperation(root.Syntax.Body!.Statements[0])
            .ShouldBeAssignableTo<IExpressionStatementOperation>()!.Operation
            .ShouldBeAssignableTo<ISimpleAssignmentOperation>()!;
        assignment.Target.ShouldBeAssignableTo<IFieldReferenceOperation>()!.Field.Name.ShouldBe("_reader");
        var rootParameter = root.Model.GetDeclaredSymbol(root.Syntax).ShouldNotBeNull().Parameters.Last();
        rootParameter.Name.ShouldBe("async");
        root.Syntax.ParameterList.Parameters.Last().Identifier.Text.ShouldBe("async");
        SymbolEqualityComparer.Default.Equals(
            assignment.Value.ShouldBeAssignableTo<IParameterReferenceOperation>()!.Parameter, rootParameter)
            .ShouldBeTrue();

        foreach (var (file, documentationId, targetId) in new[]
        {
            ("Consumer.Forward.cs", "M:Fixture.Consumer.#ctor(System.String,Fixture.IReader)",
                "M:Fixture.Consumer.#ctor(System.Int32,System.String,Fixture.IReader)"),
            ("Consumer.Entry.cs", "M:Fixture.Consumer.#ctor(Fixture.IReader)",
                "M:Fixture.Consumer.#ctor(System.String,Fixture.IReader)"),
            ("Consumer.Forward.cs", "M:Fixture.Consumer.#ctor(System.Boolean,Fixture.IReader)",
                "M:Fixture.Consumer.#ctor(System.String,Fixture.IReader)")
        })
        {
            var constructor = await ConstructorAsync(candidate, file, documentationId);
            var parameter = constructor.Model.GetDeclaredSymbol(constructor.Syntax).ShouldNotBeNull().Parameters.Last();
            parameter.Name.ShouldBe("async");
            constructor.Syntax.ParameterList.Parameters.Last().Identifier.Text.ShouldBe("async");
            var initializer = constructor.Syntax.Initializer.ShouldNotBeNull();
            var argumentSyntax = initializer.ArgumentList.Arguments.Last();
            argumentSyntax.NameColon.ShouldNotBeNull().Name.Identifier.ValueText.ShouldBe("async");
            argumentSyntax.Expression.ShouldBeOfType<IdentifierNameSyntax>().Identifier.ValueText.ShouldBe("async");
            var call = constructor.Model.GetOperation(initializer).ShouldBeAssignableTo<IInvocationOperation>()!;
            call.TargetMethod.GetDocumentationCommentId().ShouldBe(targetId);
            var argument = call.Arguments.Last();
            argument.Parameter.ShouldNotBeNull().Name.ShouldBe("async");
            argument.InConversion.IsIdentity.ShouldBeTrue();
            SymbolEqualityComparer.Default.Equals(
                argument.Value.ShouldBeAssignableTo<IParameterReferenceOperation>()!.Parameter, parameter)
                .ShouldBeTrue();
        }

        var creations = await CreationsAsync(candidate);
        creations.Select(creation => creation.Operation.Constructor!.GetDocumentationCommentId())
            .ShouldBe(CandidateCallerTargets);
        foreach (var (creation, callerName) in creations.Zip(CallerReaderNames))
        {
            var argumentSyntax = creation.Syntax.ArgumentList!.Arguments.Last();
            argumentSyntax.NameColon.ShouldNotBeNull().Name.Identifier.ValueText.ShouldBe("async");
            var argument = creation.Operation.Arguments.Last();
            argument.Parameter.ShouldNotBeNull().Name.ShouldBe("async");
            argument.Value.ShouldBeAssignableTo<IParameterReferenceOperation>()!.Parameter.Name.ShouldBe(callerName);
        }
        await fixture.AssertUntouchedAsync();
    }

    [Fact]
    public async Task blocks_constructor_chain_when_compiler_supplied_initializer_value_would_change()
    {
        var sources = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["Contracts.cs"] = StaticDependencyReuseFixture.Contracts,
            ["Consumer.cs"] = Root + "\n" + CallerLineForward,
            ["Consumer.Entry.cs"] = Entry,
            ["Callers.cs"] = Callers
        };
        using var fixture = await CreateAsync(sources: sources);
        var original = fixture.Solution;
        var forward = await ConstructorAsync(original, "Consumer.cs", ForwardId);
        var invocation = forward.Syntax.Initializer.ShouldNotBeNull().ArgumentList.Arguments[1].Expression
            .ShouldBeOfType<InvocationExpressionSyntax>();
        invocation.ArgumentList.Arguments.Count.ShouldBe(1);
        var arguments = forward.Model.GetOperation(invocation).ShouldBeAssignableTo<IInvocationOperation>()!.Arguments;
        arguments.Length.ShouldBe(2);
        var compilerArgument = arguments[1];
        compilerArgument.Value.ConstantValue.Value.ShouldBe(
            invocation.GetLocation().GetLineSpan().StartLinePosition.Line + 1);

        var plan = await new StaticDependencyIntroductionService().PrepareAsync(original, fixture.Request);

        plan.Status.ShouldBe(StaticDependencyPlanStatus.Blocked,
            "moving the constructor initializer must not silently change its compiler-supplied CallerLineNumber value");
        ShouldBlockWith(plan.Sites, ["introduction.compiler-defaults", "introduction.forwarding"], "initializer CallerLineNumber");
        plan.Documents.ShouldBeEmpty();
        plan.Closure.ShouldBeEmpty();
        plan.Changes.HasChanges.ShouldBeFalse();
        plan.Changes.ChangedSolution.ShouldBeSameAs(original);
        await fixture.AssertUntouchedAsync();
    }

    [Fact]
    public async Task blocks_constructor_chain_when_compiler_supplied_forwarding_body_value_would_change()
    {
        var bodyForward = CallerLineForward
            .Replace("this(7, AtLine(path))", "this(7, path)", StringComparison.Ordinal)
            .Replace("_ = forwarded;", "_ = AtLine(path);", StringComparison.Ordinal);
        var sources = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["Contracts.cs"] = StaticDependencyReuseFixture.Contracts,
            ["Consumer.cs"] = Root + "\n" + bodyForward,
            ["Consumer.Entry.cs"] = Entry,
            ["Callers.cs"] = Callers
        };
        using var fixture = await CreateAsync(sources: sources);
        var original = fixture.Solution;
        await StaticDependencyReuseFixture.AssertCompilesAsync(original);
        var forward = await ConstructorAsync(original, "Consumer.cs", ForwardId);
        var invocation = forward.Syntax.Body.ShouldNotBeNull().DescendantNodes()
            .OfType<InvocationExpressionSyntax>()
            .Single(call => call.Expression.ToString() == "AtLine");
        invocation.ArgumentList.Arguments.Count.ShouldBe(1);
        var arguments = forward.Model.GetOperation(invocation).ShouldBeAssignableTo<IInvocationOperation>()!.Arguments;
        arguments.Length.ShouldBe(2);
        var compilerArgument = arguments[1];
        compilerArgument.IsImplicit.ShouldBeTrue();
        compilerArgument.Value.ConstantValue.Value.ShouldBe(
            invocation.GetLocation().GetLineSpan().StartLinePosition.Line + 1);

        var plan = await new StaticDependencyIntroductionService().PrepareAsync(original, fixture.Request);

        plan.Status.ShouldBe(StaticDependencyPlanStatus.Blocked,
            "adding the root reader assignment must not change the forwarding body's compiler-supplied CallerLineNumber value");
        ShouldBlockWith(plan.Sites, ["introduction.compiler-arguments", "introduction.compiler-defaults"], "forwarding body CallerLineNumber");
        plan.Documents.ShouldBeEmpty();
        plan.Closure.ShouldBeEmpty();
        plan.Changes.HasChanges.ShouldBeFalse();
        plan.Changes.ChangedSolution.ShouldBeSameAs(original);
        await fixture.AssertUntouchedAsync();
    }

    [Fact]
    public async Task preserves_implicit_disposal_line_numbers_and_allows_unchanged_function_pointer_calls()
    {
        var disposalSource = Root + "\n" + """
            internal sealed partial class Consumer
            {
                private static int _disposedLine;

                internal static int ObserveDisposal()
                {
                    using (var resource = new LineResource())
                    {
                    }
                    return _disposedLine;
                }

                internal ref struct LineResource
                {
                    public void Dispose([System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
                    {
                        _disposedLine = line;
                    }
                }
            }
            """;
        using (var fixture = await CreateAsync(overrides: new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["Consumer.cs"] = disposalSource
        }))
        {
            var original = fixture.Solution;
            await StaticDependencyReuseFixture.AssertCompilesAsync(original);
            var document = StaticDependencyReuseFixture.Document(original, "Consumer.cs");
            var root = (await document.GetSyntaxRootAsync()).ShouldNotBeNull();
            var constructor = (await ConstructorAsync(original, "Consumer.cs", RootId)).Syntax;
            var usingStatement = root.DescendantNodes().OfType<UsingStatementSyntax>().ShouldHaveSingleItem();
            usingStatement.SpanStart.ShouldBeGreaterThan(constructor.Span.End);
            usingStatement.DescendantNodes().OfType<InvocationExpressionSyntax>().ShouldBeEmpty(
                "Dispose is called by the compiler, not by authored source");

            var plan = await new StaticDependencyIntroductionService().PrepareAsync(original, fixture.Request);

            plan.Status.ShouldBe(StaticDependencyPlanStatus.Blocked,
                "compiler-generated disposal must preserve the CallerLineNumber stored by Dispose");
            ShouldBlockWith(plan.Sites, ["introduction.compiler-invocations"], "using statement Dispose CallerLineNumber");
            plan.Documents.ShouldBeEmpty();
            plan.Closure.ShouldBeEmpty();
            plan.Changes.HasChanges.ShouldBeFalse();
            plan.Changes.ChangedSolution.ShouldBeSameAs(original);
            await fixture.AssertUntouchedAsync();
        }

        var functionPointerForward = Forward.Replace("_ = forwarded;",
            "unsafe { delegate*<int> pointer = &Value; _ = pointer(); }", StringComparison.Ordinal) + "\n" + """
            internal sealed partial class Consumer
            {
                private static int Value() => 7;
            }
            """;
        using (var fixture = await CreateAsync(overrides: new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["Consumer.Forward.cs"] = functionPointerForward
        }, allowUnsafe: true))
        {
            var original = fixture.Solution;
            await StaticDependencyReuseFixture.AssertCompilesAsync(original);
            var forward = await ConstructorAsync(original, "Consumer.Forward.cs", ForwardId);
            var pointerCall = forward.Syntax.Body.ShouldNotBeNull().DescendantNodes()
                .OfType<InvocationExpressionSyntax>().Single(call => call.Expression.ToString() == "pointer");
            forward.Model.GetOperation(pointerCall).ShouldBeAssignableTo<IFunctionPointerInvocationOperation>();

            var plan = await new StaticDependencyIntroductionService().PrepareAsync(original, fixture.Request);

            plan.Status.ShouldBe(StaticDependencyPlanStatus.Prepared,
                "an unchanged function-pointer invocation must remain safe to introduce");
            await StaticDependencyReuseFixture.AssertCompilesAsync(plan.Changes.ChangedSolution.ShouldNotBeNull());
            await fixture.AssertUntouchedAsync();
        }
    }

    [Fact]
    public async Task blocks_changed_generated_arguments_inside_nested_functions_and_initializers()
    {
        var cases = new[]
        {
            (Name: "static local function", Member: """
                internal static void Observe()
                {
                    static void Local()
                    {
                        using var resource = new R();
                    }
                    Local();
                }
                """),
            (Name: "block lambda", Member: """
                internal static System.Action Observe()
                {
                    return () =>
                    {
                        using var resource = new R();
                    };
                }
                """),
            (Name: "expression-bodied method lambda", Member: """
                internal static System.Action Observe() => () =>
                {
                    using var resource = new R();
                };
                """),
            (Name: "expression-bodied property lambda", Member: """
                internal static System.Action Observe => () =>
                {
                    using var resource = new R();
                };
                """),
            (Name: "Witness static field initializer lambda", Member: """
                internal static readonly System.Action Observe = () =>
                {
                    using var resource = new R();
                };
                """),
            (Name: "Witness constructor initializer argument lambda", Member: """
                internal Witness() : this(() =>
                {
                    using var resource = new R();
                }) { }
                private Witness(System.Action action) { }
                """),
            (Name: "lambda nested inside local function", Member: """
                internal static System.Action Observe()
                {
                    static System.Action Local() => () =>
                    {
                        using var resource = new R();
                    };
                    return Local();
                }
                """)
        };

        foreach (var (name, member) in cases)
        {
            var witness = """
                internal sealed class Witness
                {
                    private static int _disposedLine;
                    /* member */
                    internal ref struct R
                    {
                        public void Dispose([System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
                        {
                            _disposedLine = line;
                        }
                    }
                }
                """.Replace("/* member */", member, StringComparison.Ordinal);
            using var fixture = await CreateAsync(overrides: new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["Consumer.cs"] = Root + "\n" + witness
            });
            var original = fixture.Solution;
            var compilation = await StaticDependencyReuseFixture.AssertCompilesAsync(original);
            var document = StaticDependencyReuseFixture.Document(original, "Consumer.cs");
            var root = (await document.GetSyntaxRootAsync()).ShouldNotBeNull();
            var consumer = root.DescendantNodes().OfType<ClassDeclarationSyntax>()
                .Single(declaration => declaration.Identifier.ValueText == "Consumer");
            var witnessType = root.DescendantNodes().OfType<ClassDeclarationSyntax>()
                .Single(declaration => declaration.Identifier.ValueText == "Witness");
            witnessType.SpanStart.ShouldBeGreaterThan(consumer.Span.End, name);
            var usingDeclaration = witnessType.DescendantNodes().OfType<LocalDeclarationStatementSyntax>()
                .Single(declaration => declaration.UsingKeyword != default);
            usingDeclaration.DescendantNodes().OfType<InvocationExpressionSyntax>().ShouldBeEmpty(
                "Dispose is compiler generated in " + name);
            var witnessSymbol = compilation.GetTypeByMetadataName("Fixture.Witness").ShouldNotBeNull();
            witnessSymbol.GetMembers("_disposedLine").OfType<IFieldSymbol>().ShouldHaveSingleItem();
            var dispose = witnessSymbol.GetTypeMembers("R").ShouldHaveSingleItem()
                .GetMembers("Dispose").OfType<IMethodSymbol>().ShouldHaveSingleItem();
            dispose.Parameters.ShouldHaveSingleItem().GetAttributes()
                .ShouldContain(attribute => attribute.AttributeClass != null
                    && attribute.AttributeClass.Name == "CallerLineNumberAttribute");

            var acquired = await StaticDependencyPreparation.AcquireAsync(original, fixture.Request.Selection,
                fixture.Request.ExpectedSourceFingerprint, CancellationToken.None);
            acquired.Blockers.ShouldBeEmpty(name);
            var receiver = compilation.GetTypeByMetadataName("Fixture.IReader").ShouldNotBeNull();
            var callerParameters = fixture.Request.Callers.Select(binding =>
                DocumentationCommentId.GetSymbolsForDeclarationId(binding.MethodDocumentationId, compilation)
                    .OfType<IMethodSymbol>().ShouldHaveSingleItem().Parameters[binding.ParameterOrdinal]).ToArray();
            var closure = new StaticDependencyIntroductionClosure(acquired.Preparation.ShouldNotBeNull(),
                fixture.Request, receiver);
            (await closure.AnalyzeAsync(callerParameters, CancellationToken.None)).ShouldBeEmpty(name);
            var candidate = await closure.IntroduceAsync(original, CancellationToken.None);
            await StaticDependencyReuseFixture.AssertCompilesAsync(candidate);
            var candidateRoot = (await StaticDependencyReuseFixture.Document(candidate, "Consumer.cs")
                .GetSyntaxRootAsync()).ShouldNotBeNull();
            var candidateUsing = candidateRoot.DescendantNodes().OfType<ClassDeclarationSyntax>()
                .Single(declaration => declaration.Identifier.ValueText == "Witness")
                .DescendantNodes().OfType<LocalDeclarationStatementSyntax>()
                .Single(declaration => declaration.UsingKeyword != default);
            candidateUsing.GetLocation().GetLineSpan().StartLinePosition.Line
                .ShouldBeGreaterThan(usingDeclaration.GetLocation().GetLineSpan().StartLinePosition.Line, name);

            var plan = await new StaticDependencyIntroductionService().PrepareAsync(original, fixture.Request);

            plan.Status.ShouldBe(StaticDependencyPlanStatus.Blocked,
                "compiler-generated Dispose arguments must keep their original CallerLineNumber in " + name);
            ShouldBlockWith(plan.Sites, ["introduction.compiler-invocations"], "generated Dispose: " + name);
            plan.Documents.ShouldBeEmpty(name);
            plan.Closure.ShouldBeEmpty(name);
            plan.Changes.HasChanges.ShouldBeFalse(name);
            plan.Changes.ChangedSolution.ShouldBeSameAs(original, name);
            await fixture.AssertUntouchedAsync();
        }
    }

    [Fact]
    public async Task allows_selected_calls_nested_in_other_invocation_arguments()
    {
        const string sourceCall = "FileAlias.ReadAllText(path: path + \"-root\")";
        const string readerCall = "this._reader.ReadAllText(path: path + \"-root\")";
        var cases = new[]
        {
            (Name: "collection Add", Expression: $"new List<string> {{ {sourceCall} }}[0]",
                AllowUnsafe: false, DynamicBinder: false),
            (Name: "function pointer", Expression: $"identity({sourceCall})",
                AllowUnsafe: true, DynamicBinder: false),
            (Name: "dynamic Replace", Expression: $"((dynamic)path).Replace(\"x\", {sourceCall})",
                AllowUnsafe: false, DynamicBinder: true)
        };

        foreach (var (name, expression, allowUnsafe, dynamicBinder) in cases)
        {
            var root = Root.Replace("_initial = " + sourceCall + ";",
                (allowUnsafe ? "delegate*<string, string> identity = &Identity;\n        " : "")
                + "_initial = " + expression + ";", StringComparison.Ordinal);
            if (name == "collection Add")
                root = "using System.Collections.Generic;\n" + root;
            if (allowUnsafe)
                root = root.Replace("internal sealed partial class Consumer", "internal unsafe sealed partial class Consumer",
                        StringComparison.Ordinal)
                    .Replace("private readonly string _initial;",
                        "private readonly string _initial;\n    private static string Identity(string value) => value;",
                        StringComparison.Ordinal);

            using var fixture = await CreateAsync(overrides: new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["Consumer.cs"] = root
            }, allowUnsafe: allowUnsafe, dynamicBinder: dynamicBinder);
            var original = fixture.Solution;
            await StaticDependencyReuseFixture.AssertCompilesAsync(original);
            var before = await ConstructorAsync(original, "Consumer.cs", RootId);
            var selected = before.Syntax.Body!.DescendantNodes().OfType<InvocationExpressionSyntax>()
                .Single(call => call.ToString() == sourceCall);
            before.Model.GetOperation(selected).ShouldBeAssignableTo<IInvocationOperation>()!
                .TargetMethod.GetDocumentationCommentId().ShouldBe(SourceId, name);
            AssertOuterBinding(before);

            var plan = await new StaticDependencyIntroductionService().PrepareAsync(original, fixture.Request);

            plan.Status.ShouldBe(StaticDependencyPlanStatus.Prepared, name);
            var candidate = plan.Changes.ChangedSolution.ShouldNotBeNull();
            await StaticDependencyReuseFixture.AssertCompilesAsync(candidate);
            var after = await ConstructorAsync(candidate, "Consumer.cs",
                "M:Fixture.Consumer.#ctor(System.Int32,System.String,Fixture.IReader)");
            var mapped = after.Syntax.Body!.DescendantNodes().OfType<InvocationExpressionSyntax>()
                .Single(call => call.ToString() == readerCall);
            after.Model.GetOperation(mapped).ShouldBeAssignableTo<IInvocationOperation>()!
                .TargetMethod.GetDocumentationCommentId().ShouldBe(TargetId, name);
            after.Syntax.Body.ToString().Contains(expression.Replace(sourceCall, readerCall,
                StringComparison.Ordinal), StringComparison.Ordinal).ShouldBeTrue(name);
            AssertOuterBinding(after);
            await fixture.AssertUntouchedAsync();

            void AssertOuterBinding((ConstructorDeclarationSyntax Syntax, SemanticModel Model) constructor)
            {
                if (name == "collection Add")
                {
                    var creation = constructor.Syntax.Body!.DescendantNodes().OfType<ObjectCreationExpressionSyntax>()
                        .Single(node => node.Type.ToString() == "List<string>");
                    var add = constructor.Model.GetOperation(creation).ShouldBeAssignableTo<IObjectCreationOperation>()!
                        .Initializer.ShouldNotBeNull().Initializers.ShouldHaveSingleItem()
                        .ShouldBeAssignableTo<IInvocationOperation>()!;
                    add.TargetMethod.Name.ShouldBe("Add");
                    add.TargetMethod.ContainingType.ToDisplayString().ShouldBe("System.Collections.Generic.List<string>");
                    add.Arguments.Length.ShouldBe(1);
                    return;
                }

                var outer = constructor.Syntax.Body!.DescendantNodes().OfType<InvocationExpressionSyntax>()
                    .Single(call => call.Expression.ToString() ==
                        (name == "function pointer" ? "identity" : "((dynamic)path).Replace"));
                if (name == "function pointer")
                {
                    var pointer = constructor.Model.GetOperation(outer)
                        .ShouldBeAssignableTo<IFunctionPointerInvocationOperation>()!;
                    pointer.Target.ShouldBeAssignableTo<ILocalReferenceOperation>()!
                        .Local.Name.ShouldBe("identity");
                    pointer.Arguments.Length.ShouldBe(1);
                }
                else
                {
                    var dynamicCall = constructor.Model.GetOperation(outer)
                        .ShouldBeAssignableTo<IDynamicInvocationOperation>()!;
                    dynamicCall.Operation.ShouldBeAssignableTo<IDynamicMemberReferenceOperation>()!
                        .MemberName.ShouldBe("Replace");
                    dynamicCall.Arguments.Length.ShouldBe(2);
                }
            }
        }
    }

    [Fact]
    public async Task allows_selected_call_in_implicit_params_array()
    {
        const string sourceCall = "FileAlias.ReadAllText(path: path + \"-root\")";
        const string readerCall = "this._reader.ReadAllText(path: path + \"-root\")";
        var root = Root.Replace("_initial = FileAlias.ReadAllText(path: path + \"-root\");",
            "_initial = Join(FileAlias.ReadAllText(path: path + \"-root\"));\n        static string Join(params string[] values) => string.Join(\",\", values);",
            StringComparison.Ordinal);
        root.ShouldNotBe(Root, "the fixture replacement must not silently miss");

        using var fixture = await CreateAsync(overrides: new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["Consumer.cs"] = root
        });
        var original = fixture.Solution;
        await StaticDependencyReuseFixture.AssertCompilesAsync(original);
        var before = await ConstructorAsync(original, "Consumer.cs", RootId);
        var sourceSyntax = before.Syntax.Body!.DescendantNodes().OfType<InvocationExpressionSyntax>()
            .Single(call => call.ToString() == sourceCall);
        var source = before.Model.GetOperation(sourceSyntax).ShouldBeAssignableTo<IInvocationOperation>()!;
        source.TargetMethod.GetDocumentationCommentId().ShouldBe(SourceId);
        var outerSyntax = before.Syntax.Body.DescendantNodes().OfType<InvocationExpressionSyntax>()
            .Single(call => call.Expression.ToString() == "Join");
        var outer = before.Model.GetOperation(outerSyntax).ShouldBeAssignableTo<IInvocationOperation>()!;
        var paramArray = outer.Arguments.ShouldHaveSingleItem();
        paramArray.IsImplicit.ShouldBeTrue();
        paramArray.ArgumentKind.ShouldBe(ArgumentKind.ParamArray);
        var array = paramArray.Value.ShouldBeAssignableTo<IArrayCreationOperation>()!;
        var selected = array.Initializer.ShouldNotBeNull().ElementValues.ShouldHaveSingleItem()
            .ShouldBeAssignableTo<IInvocationOperation>()!;
        selected.Syntax.Span.ShouldBe(source.Syntax.Span);
        selected.TargetMethod.GetDocumentationCommentId().ShouldBe(SourceId);

        var plan = await new StaticDependencyIntroductionService().PrepareAsync(original, fixture.Request);

        plan.Status.ShouldBe(StaticDependencyPlanStatus.Prepared);
        var candidate = plan.Changes.ChangedSolution.ShouldNotBeNull();
        await StaticDependencyReuseFixture.AssertCompilesAsync(candidate);
        var after = await ConstructorAsync(candidate, "Consumer.cs",
            "M:Fixture.Consumer.#ctor(System.Int32,System.String,Fixture.IReader)");
        var mappedSyntax = after.Syntax.Body!.DescendantNodes().OfType<InvocationExpressionSyntax>()
            .Single(call => call.ToString() == readerCall);
        var mapped = after.Model.GetOperation(mappedSyntax).ShouldBeAssignableTo<IInvocationOperation>()!;
        mapped.TargetMethod.GetDocumentationCommentId().ShouldBe(TargetId);
        mapped.Arguments.ShouldHaveSingleItem().Syntax.ToString().ShouldBe("path: path + \"-root\"");
        var afterOuterSyntax = after.Syntax.Body.DescendantNodes().OfType<InvocationExpressionSyntax>()
            .Single(call => call.Expression.ToString() == "Join");
        afterOuterSyntax.ToString().ShouldBe(outerSyntax.ToString().Replace(sourceCall, readerCall,
            StringComparison.Ordinal));
        var afterOuter = after.Model.GetOperation(afterOuterSyntax).ShouldBeAssignableTo<IInvocationOperation>()!;
        afterOuter.TargetMethod.GetDocumentationCommentId().ShouldBe(outer.TargetMethod.GetDocumentationCommentId());
        afterOuter.TargetMethod.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat).ShouldBe(
            outer.TargetMethod.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat));
        var afterParamArray = afterOuter.Arguments.ShouldHaveSingleItem();
        afterParamArray.IsImplicit.ShouldBeTrue();
        afterParamArray.Parameter!.Ordinal.ShouldBe(paramArray.Parameter!.Ordinal);
        afterParamArray.ArgumentKind.ShouldBe(paramArray.ArgumentKind);
        afterParamArray.Parameter.Type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat).ShouldBe(
            paramArray.Parameter.Type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat));
        afterParamArray.InConversion.IsIdentity.ShouldBe(paramArray.InConversion.IsIdentity);
        afterParamArray.OutConversion.IsIdentity.ShouldBe(paramArray.OutConversion.IsIdentity);
        afterParamArray.Value.Type!.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat).ShouldBe(
            paramArray.Value.Type!.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat));
        var mappedInArray = afterParamArray.Value.ShouldBeAssignableTo<IArrayCreationOperation>()!
            .Initializer.ShouldNotBeNull().ElementValues.ShouldHaveSingleItem()
            .ShouldBeAssignableTo<IInvocationOperation>()!;
        mappedInArray.TargetMethod.GetDocumentationCommentId().ShouldBe(TargetId);
        mappedInArray.Syntax.ToString().ShouldBe(readerCall);
        await fixture.AssertUntouchedAsync();
    }

    [Fact]
    public async Task allows_selected_call_in_dynamic_receiver()
    {
        const string sourceCall = "FileAlias.ReadAllText(path: path + \"-root\")";
        const string readerCall = "this._reader.ReadAllText(path: path + \"-root\")";
        var root = Root.Replace("_initial = FileAlias.ReadAllText(path: path + \"-root\");",
            "_initial = ((dynamic)FileAlias.ReadAllText(path: path + \"-root\")).Trim();",
            StringComparison.Ordinal);
        root.ShouldNotBe(Root, "the fixture replacement must not silently miss");

        using var fixture = await CreateAsync(overrides: new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["Consumer.cs"] = root
        }, dynamicBinder: true);
        var original = fixture.Solution;
        var originalCompilation = await StaticDependencyReuseFixture.AssertCompilesAsync(original);
        var before = await ConstructorAsync(original, "Consumer.cs", RootId);
        var sourceSyntax = before.Syntax.Body!.DescendantNodes().OfType<InvocationExpressionSyntax>()
            .Single(call => call.ToString() == sourceCall);
        var source = before.Model.GetOperation(sourceSyntax).ShouldBeAssignableTo<IInvocationOperation>()!;
        source.TargetMethod.GetDocumentationCommentId().ShouldBe(SourceId);
        var outerSyntax = before.Syntax.Body.DescendantNodes().OfType<InvocationExpressionSyntax>()
            .Single(call => call.Expression.ToString() == "((dynamic)FileAlias.ReadAllText(path: path + \"-root\")).Trim");
        var outer = before.Model.GetOperation(outerSyntax).ShouldBeAssignableTo<IDynamicInvocationOperation>()!;
        var outerMember = outer.Operation.ShouldBeAssignableTo<IDynamicMemberReferenceOperation>()!;
        outerMember.MemberName.ShouldBe("Trim");
        outer.Arguments.ShouldBeEmpty();
        outerMember.Instance.ShouldNotBeNull().DescendantsAndSelf().OfType<IInvocationOperation>()
            .ShouldHaveSingleItem().Syntax.Span.ShouldBe(source.Syntax.Span);

        var plan = await new StaticDependencyIntroductionService().PrepareAsync(original, fixture.Request);

        plan.Status.ShouldBe(StaticDependencyPlanStatus.Prepared);
        var candidate = plan.Changes.ChangedSolution.ShouldNotBeNull();
        await StaticDependencyReuseFixture.AssertCompilesAsync(candidate);
        var after = await ConstructorAsync(candidate, "Consumer.cs",
            "M:Fixture.Consumer.#ctor(System.Int32,System.String,Fixture.IReader)");
        var mappedSyntax = after.Syntax.Body!.DescendantNodes().OfType<InvocationExpressionSyntax>()
            .Single(call => call.ToString() == readerCall);
        var mapped = after.Model.GetOperation(mappedSyntax).ShouldBeAssignableTo<IInvocationOperation>()!;
        mapped.TargetMethod.GetDocumentationCommentId().ShouldBe(TargetId);
        var afterOuterSyntax = after.Syntax.Body.DescendantNodes().OfType<InvocationExpressionSyntax>()
            .Single(call => call.Expression.ToString() == "((dynamic)this._reader.ReadAllText(path: path + \"-root\")).Trim");
        afterOuterSyntax.ToString().ShouldBe(outerSyntax.ToString().Replace(sourceCall, readerCall,
            StringComparison.Ordinal));
        var afterOuter = after.Model.GetOperation(afterOuterSyntax).ShouldBeAssignableTo<IDynamicInvocationOperation>()!;
        var afterMember = afterOuter.Operation.ShouldBeAssignableTo<IDynamicMemberReferenceOperation>()!;
        afterMember.MemberName.ShouldBe(outerMember.MemberName);
        afterOuter.Arguments.ShouldBeEmpty();
        afterMember.Instance.ShouldNotBeNull().DescendantsAndSelf().OfType<IInvocationOperation>()
            .ShouldHaveSingleItem().TargetMethod.GetDocumentationCommentId().ShouldBe(TargetId);

        var acquired = await StaticDependencyPreparation.AcquireAsync(original, fixture.Request.Selection,
            fixture.Request.ExpectedSourceFingerprint, CancellationToken.None);
        acquired.Blockers.ShouldBeEmpty();
        var receiver = originalCompilation.GetTypeByMetadataName("Fixture.IReader").ShouldNotBeNull();
        var callerParameters = fixture.Request.Callers.Select(binding =>
            DocumentationCommentId.GetSymbolsForDeclarationId(binding.MethodDocumentationId, originalCompilation)
                .OfType<IMethodSymbol>().ShouldHaveSingleItem().Parameters[binding.ParameterOrdinal]).ToArray();
        var closure = new StaticDependencyIntroductionClosure(acquired.Preparation.ShouldNotBeNull(), fixture.Request,
            receiver);
        (await closure.AnalyzeAsync(callerParameters, CancellationToken.None)).ShouldBeEmpty();
        var introduced = await closure.IntroduceAsync(original, CancellationToken.None);
        await StaticDependencyReuseFixture.AssertCompilesAsync(introduced);

        var annotations = new List<SyntaxAnnotation>();
        foreach (var file in new[] { "Consumer.cs", "Consumer.Forward.cs" })
        {
            var document = StaticDependencyReuseFixture.Document(introduced, file);
            var sourceRoot = (await document.GetSyntaxRootAsync()).ShouldNotBeNull();
            var sourceInvocation = sourceRoot.DescendantNodes().OfType<InvocationExpressionSyntax>()
                .Single(call => call.Expression.ToString() is "FileAlias.ReadAllText" or "System.IO.File.ReadAllText");
            var preparedDocument = StaticDependencyReuseFixture.Document(candidate, file);
            var preparedRoot = (await preparedDocument.GetSyntaxRootAsync()).ShouldNotBeNull();
            var mappedInvocation = preparedRoot.DescendantNodes().OfType<InvocationExpressionSyntax>()
                .Single(call => call.Expression.ToString() == "this._reader.ReadAllText");
            var annotation = new SyntaxAnnotation();
            annotations.Add(annotation);
            introduced = introduced.WithDocumentSyntaxRoot(document.Id, sourceRoot.ReplaceNode(sourceInvocation,
                mappedInvocation.WithTriviaFrom(sourceInvocation).WithAdditionalAnnotations(annotation)));
        }
        closure.RecordSelectedCalls(annotations);
        (await closure.VerifyAsync(introduced, CancellationToken.None)).Blockers.ShouldBeEmpty();

        foreach (var corruption in new[] { "member", "receiver" })
        {
            var document = StaticDependencyReuseFixture.Document(introduced, "Consumer.cs");
            var documentRoot = (await document.GetSyntaxRootAsync()).ShouldNotBeNull();
            var dynamicOuter = documentRoot.DescendantNodes().OfType<InvocationExpressionSyntax>()
                .Single(call => call.Expression.ToString() == "((dynamic)this._reader.ReadAllText(path: path + \"-root\")).Trim");
            InvocationExpressionSyntax changed;
            if (corruption == "member")
            {
                var member = dynamicOuter.Expression.ShouldBeOfType<MemberAccessExpressionSyntax>();
                changed = dynamicOuter.WithExpression(member.WithName(SyntaxFactory.IdentifierName("ToUpperInvariant")));
            }
            else
            {
                var selected = dynamicOuter.GetAnnotatedNodes(annotations[0]).OfType<InvocationExpressionSyntax>()
                    .ShouldHaveSingleItem();
                // Parenthesized so the corrupted tree is also what its text parses to.
                var concatenated = SyntaxFactory.ParenthesizedExpression(SyntaxFactory.BinaryExpression(
                    SyntaxKind.AddExpression, selected.WithoutTrivia(),
                    SyntaxFactory.LiteralExpression(SyntaxKind.StringLiteralExpression,
                        SyntaxFactory.Literal("")))).WithTriviaFrom(selected);
                changed = dynamicOuter.ReplaceNode(selected, concatenated);
            }

            var corrupted = introduced.WithDocumentSyntaxRoot(document.Id, documentRoot.ReplaceNode(dynamicOuter, changed));
            await StaticDependencyReuseFixture.AssertCompilesAsync(corrupted);
            var result = await closure.VerifyAsync(corrupted, CancellationToken.None);

            ShouldBlockWith(result.Blockers, ["introduction.compiler-arguments"], "changing the dynamic outer " + corruption + " must block");
            result.Changes.ShouldBeEmpty("a changed dynamic outer " + corruption + " cannot expose partial changes");
        }

        await fixture.AssertUntouchedAsync();
    }

    [Fact]
    public async Task rejects_reordered_outer_expression_around_selected_call()
    {
        const string sourceCall = "FileAlias.ReadAllText(path: path + \"-root\")";
        const string readerCall = "this._reader.ReadAllText(path: path + \"-root\")";
        var cases = new[]
        {
            (Name: "ordinary", Expression: $"Identity({sourceCall} + \"suffix\")",
                AllowUnsafe: false, DynamicBinder: false),
            (Name: "function pointer", Expression: $"identity({sourceCall} + \"suffix\")",
                AllowUnsafe: true, DynamicBinder: false),
            (Name: "dynamic", Expression: $"((dynamic)path).Replace(\"x\", {sourceCall} + \"suffix\")",
                AllowUnsafe: false, DynamicBinder: true)
        };

        foreach (var (name, expression, allowUnsafe, dynamicBinder) in cases)
        {
            var rootSource = Root.Replace("_initial = " + sourceCall + ";",
                (allowUnsafe ? "delegate*<string, string> identity = &Identity;\n        " : "")
                + "_initial = " + expression + ";", StringComparison.Ordinal);
            if (name != "dynamic")
                rootSource = rootSource.Replace("private readonly string _initial;",
                    "private readonly string _initial;\n    private static string Identity(string value) => value;",
                    StringComparison.Ordinal);
            if (allowUnsafe)
                rootSource = rootSource.Replace("internal sealed partial class Consumer",
                    "internal unsafe sealed partial class Consumer", StringComparison.Ordinal);

            using var fixture = await CreateAsync(overrides: new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["Consumer.cs"] = rootSource
            }, allowUnsafe: allowUnsafe, dynamicBinder: dynamicBinder);
            var original = fixture.Solution;
            var originalCompilation = await StaticDependencyReuseFixture.AssertCompilesAsync(original);
            var before = await ConstructorAsync(original, "Consumer.cs", RootId);
            var selected = before.Syntax.Body!.DescendantNodes().OfType<InvocationExpressionSyntax>()
                .Single(call => call.ToString() == sourceCall);
            before.Model.GetOperation(selected).ShouldBeAssignableTo<IInvocationOperation>()!
                .TargetMethod.GetDocumentationCommentId().ShouldBe(SourceId, name);
            var outer = before.Syntax.Body.DescendantNodes().OfType<InvocationExpressionSyntax>()
                .Single(call => call.Expression.ToString() == (name switch
                {
                    "ordinary" => "Identity",
                    "function pointer" => "identity",
                    _ => "((dynamic)path).Replace"
                }));
            switch (name)
            {
                case "function pointer":
                    before.Model.GetOperation(outer).ShouldBeAssignableTo<IFunctionPointerInvocationOperation>();
                    break;
                case "dynamic":
                    before.Model.GetOperation(outer).ShouldBeAssignableTo<IDynamicInvocationOperation>();
                    break;
                default:
                    before.Model.GetOperation(outer).ShouldBeAssignableTo<IInvocationOperation>();
                    break;
            }

            var plan = await new StaticDependencyIntroductionService().PrepareAsync(original, fixture.Request);
            plan.Status.ShouldBe(StaticDependencyPlanStatus.Prepared, name);
            var prepared = plan.Changes.ChangedSolution.ShouldNotBeNull();
            await StaticDependencyReuseFixture.AssertCompilesAsync(prepared);
            var preparedRoot = await ConstructorAsync(prepared, "Consumer.cs",
                "M:Fixture.Consumer.#ctor(System.Int32,System.String,Fixture.IReader)");
            preparedRoot.Syntax.Body!.DescendantNodes().OfType<InvocationExpressionSyntax>()
                .ShouldContain(call => call.ToString() == readerCall, name);

            var acquired = await StaticDependencyPreparation.AcquireAsync(original, fixture.Request.Selection,
                fixture.Request.ExpectedSourceFingerprint, CancellationToken.None);
            acquired.Blockers.ShouldBeEmpty(name);
            var receiver = originalCompilation.GetTypeByMetadataName("Fixture.IReader").ShouldNotBeNull();
            var callerParameters = fixture.Request.Callers.Select(binding =>
                DocumentationCommentId.GetSymbolsForDeclarationId(binding.MethodDocumentationId, originalCompilation)
                    .OfType<IMethodSymbol>().ShouldHaveSingleItem().Parameters[binding.ParameterOrdinal]).ToArray();
            var closure = new StaticDependencyIntroductionClosure(acquired.Preparation.ShouldNotBeNull(),
                fixture.Request, receiver);
            (await closure.AnalyzeAsync(callerParameters, CancellationToken.None)).ShouldBeEmpty(name);
            var introduced = await closure.IntroduceAsync(original, CancellationToken.None);
            await StaticDependencyReuseFixture.AssertCompilesAsync(introduced);

            var annotations = new List<SyntaxAnnotation>();
            foreach (var file in new[] { "Consumer.cs", "Consumer.Forward.cs" })
            {
                var document = StaticDependencyReuseFixture.Document(introduced, file);
                var sourceRoot = (await document.GetSyntaxRootAsync()).ShouldNotBeNull();
                var sourceInvocation = sourceRoot.DescendantNodes().OfType<InvocationExpressionSyntax>()
                    .Single(call => call.Expression.ToString() is "FileAlias.ReadAllText" or "System.IO.File.ReadAllText");
                var preparedDocument = StaticDependencyReuseFixture.Document(prepared, file);
                var mappedRoot = (await preparedDocument.GetSyntaxRootAsync()).ShouldNotBeNull();
                var mappedInvocation = mappedRoot.DescendantNodes().OfType<InvocationExpressionSyntax>()
                    .Single(call => call.Expression.ToString() == "this._reader.ReadAllText");
                var annotation = new SyntaxAnnotation();
                annotations.Add(annotation);
                introduced = introduced.WithDocumentSyntaxRoot(document.Id, sourceRoot.ReplaceNode(sourceInvocation,
                    mappedInvocation.WithTriviaFrom(sourceInvocation).WithAdditionalAnnotations(annotation)));
            }
            closure.RecordSelectedCalls(annotations);
            await StaticDependencyReuseFixture.AssertCompilesAsync(introduced);
            var control = await closure.VerifyAsync(introduced, CancellationToken.None);
            control.Blockers.ShouldBeEmpty("the clean mapped control must verify before the corruption: " + name);

            var consumerDocument = StaticDependencyReuseFixture.Document(introduced, "Consumer.cs");
            var consumerRoot = (await consumerDocument.GetSyntaxRootAsync()).ShouldNotBeNull();
            var concat = consumerRoot.DescendantNodes().OfType<BinaryExpressionSyntax>()
                .Single(node => node.IsKind(SyntaxKind.AddExpression)
                    && node.Left.HasAnnotation(annotations[0]));
            concat.Right.ToString().ShouldBe("\"suffix\"", name);
            var swapped = concat.WithLeft(concat.Right).WithRight(concat.Left);
            var corrupted = introduced.WithDocumentSyntaxRoot(consumerDocument.Id,
                consumerRoot.ReplaceNode(concat, swapped));
            await StaticDependencyReuseFixture.AssertCompilesAsync(corrupted);
            var corruptedRoot = (await StaticDependencyReuseFixture.Document(corrupted, "Consumer.cs")
                .GetSyntaxRootAsync()).ShouldNotBeNull();
            corruptedRoot.GetAnnotatedNodes(annotations[0]).ShouldHaveSingleItem();

            var result = await closure.VerifyAsync(corrupted, CancellationToken.None);

            ShouldBlockWith(result.Blockers, ["introduction.compiler-arguments"],
                "Block a reordered outer expression around the selected call: " + name);
            result.Changes.ShouldBeEmpty("a blocked candidate must expose zero changes: " + name);
            await fixture.AssertUntouchedAsync();
        }
    }

    [Fact]
    public async Task compares_bound_compiler_generated_arguments_without_false_refusals()
    {
        const string synchronousResource = """
            internal ref struct LineResource
            {
                public void Dispose([System.Runtime.CompilerServices.CallerLineNumber] int line = 0) { }
            }
            """;
        const string asynchronousResource = """
            internal sealed class AsyncLineResource
            {
                public System.Threading.Tasks.ValueTask DisposeAsync(
                    [System.Runtime.CompilerServices.CallerLineNumber] int line = 0) => default;
            }
            """;
        const string asynchronousSequence = """
            internal sealed class LineSequence
            {
                public LineEnumerator GetAsyncEnumerator(
                    [System.Runtime.CompilerServices.CallerLineNumber] int line = 0) => new(line);
            }
            internal sealed class LineEnumerator(int line)
            {
                public int Current => line;
                public System.Threading.Tasks.ValueTask<bool> MoveNextAsync() => new(false);
                public System.Threading.Tasks.ValueTask DisposeAsync() => default;
            }
            """;
        var cases = new[]
        {
            (Name: "using declaration", Source: """
                internal sealed partial class Consumer
                {
                    internal static void ObserveDisposal()
                    {
                        using var resource = new LineResource();
                    }
                }
                """ + "\n" + synchronousResource, MustBlock: true, NeedsDynamicBinder: false),
            (Name: "await using declaration", Source: """
                internal sealed partial class Consumer
                {
                    internal static async System.Threading.Tasks.Task ObserveAsyncDisposal()
                    {
                        await using var resource = new AsyncLineResource();
                    }
                }
                """ + "\n" + asynchronousResource, MustBlock: true, NeedsDynamicBinder: false),
            (Name: "await foreach", Source: """
                internal sealed partial class Consumer
                {
                    internal static async System.Threading.Tasks.Task ObserveAsyncEnumeration()
                    {
                        await foreach (var value in new LineSequence())
                            _ = value;
                    }
                }
                """ + "\n" + asynchronousSequence, MustBlock: true, NeedsDynamicBinder: false),
            (Name: "property accessor using declaration", Source: """
                internal sealed partial class Consumer
                {
                    internal int ObservedLine
                    {
                        get
                        {
                            using var resource = new LineResource();
                            return _code;
                        }
                    }
                }
                """ + "\n" + synchronousResource, MustBlock: true, NeedsDynamicBinder: false),
            (Name: "parameterless Dispose wins overload resolution", Source: """
                internal sealed partial class Consumer
                {
                    internal static void ObserveDisposal()
                    {
                        using var resource = new LineResource();
                    }
                }
                internal ref struct LineResource
                {
                    public void Dispose() { }
                    public void Dispose([System.Runtime.CompilerServices.CallerLineNumber] int line = 0) { }
                }
                """, MustBlock: false, NeedsDynamicBinder: false),
            (Name: "unchanged dynamic invocation", Source: "", MustBlock: false, NeedsDynamicBinder: true)
        };

        foreach (var (name, source, mustBlock, needsDynamicBinder) in cases)
        {
            var root = name == "unchanged dynamic invocation"
                ? Root.Replace("_code = code;", "_code = code;\n        _ = ((dynamic)path).ToString();",
                    StringComparison.Ordinal)
                : Root;
            using var fixture = await CreateAsync(overrides: new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["Consumer.cs"] = root + "\n" + source
            }, dynamicBinder: needsDynamicBinder);
            var original = fixture.Solution;
            await StaticDependencyReuseFixture.AssertCompilesAsync(original);
            if (needsDynamicBinder)
            {
                var constructor = await ConstructorAsync(original, "Consumer.cs", RootId);
                var dynamicCall = constructor.Syntax.Body.ShouldNotBeNull().DescendantNodes()
                    .OfType<InvocationExpressionSyntax>()
                    .Single(call => call.Expression.ToString() == "((dynamic)path).ToString");
                constructor.Model.GetOperation(dynamicCall).ShouldBeAssignableTo<IDynamicInvocationOperation>();
            }

            var plan = await new StaticDependencyIntroductionService().PrepareAsync(original, fixture.Request);

            if (mustBlock)
            {
                ShouldBlockWith(plan.Sites, ["introduction.compiler-invocations"],
                    "compiler-generated arguments must block " + name);
                plan.Status.ShouldBe(StaticDependencyPlanStatus.Blocked, name);
                plan.Documents.ShouldBeEmpty(name);
                plan.Closure.ShouldBeEmpty(name);
                plan.Changes.HasChanges.ShouldBeFalse(name);
                plan.Changes.ChangedSolution.ShouldBeSameAs(original, name);
            }
            else
            {
                plan.Status.ShouldBe(StaticDependencyPlanStatus.Prepared, name);
                await StaticDependencyReuseFixture.AssertCompilesAsync(plan.Changes.ChangedSolution.ShouldNotBeNull());
            }
            await fixture.AssertUntouchedAsync();
        }
    }

    [Fact]
    public async Task blocks_changed_document_compiler_supplied_values_outside_forwarding_invocations()
    {
        var forward = CallerLineForward
            .Replace("this(7, AtLine(path))", "this(7, path)", StringComparison.Ordinal);
        var cases = new[]
        {
            (Name: "object creation", Source: Root + "\n" + forward
                .Replace("_ = forwarded;", "_code = new LineStamp().Line;", StringComparison.Ordinal) + "\n" + """
                internal sealed class LineStamp
                {
                    internal int Line { get; }
                    internal LineStamp([System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
                    {
                        Line = line;
                    }
                }
                """, IsCreation: true),
            (Name: "later helper call", Source: Root + "\n" + forward
                .Replace("_ = forwarded;", "_code = ReadLine();", StringComparison.Ordinal)
                .Replace("private static string AtLine(string path,\n        [System.Runtime.CompilerServices.CallerLineNumber] int line = 0) => path + line;",
                    "private static int ReadLine() => AtLine();\n" +
                    "    private static int AtLine([System.Runtime.CompilerServices.CallerLineNumber] int line = 0) => line;",
                    StringComparison.Ordinal), IsCreation: false)
        };

        foreach (var (name, source, isCreation) in cases)
        {
            var sources = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["Contracts.cs"] = StaticDependencyReuseFixture.Contracts,
                ["Consumer.cs"] = source,
                ["Consumer.Entry.cs"] = Entry,
                ["Callers.cs"] = Callers
            };
            using var fixture = await CreateAsync(sources: sources);
            var original = fixture.Solution;
            await StaticDependencyReuseFixture.AssertCompilesAsync(original);
            await StaticDependencyReuseFixture.AssertCompleteAsync(original);
            var constructor = await ConstructorAsync(original, "Consumer.cs", ForwardId);
            var selectedCall = constructor.Syntax.Body.ShouldNotBeNull().DescendantNodes()
                .OfType<InvocationExpressionSyntax>()
                .Single(call => call.ToString() == "System.IO.File.ReadAllText(path)");
            constructor.Model.GetOperation(selectedCall).ShouldBeAssignableTo<IInvocationOperation>()!
                .TargetMethod.GetDocumentationCommentId().ShouldBe(SourceId);

            IArgumentOperation compilerArgument;
            SyntaxNode compilerCall;
            if (isCreation)
            {
                var creation = constructor.Syntax.Body.DescendantNodes()
                    .OfType<ObjectCreationExpressionSyntax>()
                    .Single(node => node.Type.ToString() == "LineStamp");
                creation.ArgumentList.ShouldNotBeNull().Arguments.ShouldBeEmpty();
                compilerCall = creation;
                compilerArgument = constructor.Model.GetOperation(creation)
                    .ShouldBeAssignableTo<IObjectCreationOperation>()!.Arguments.ShouldHaveSingleItem();
            }
            else
            {
                var bodyCall = constructor.Syntax.Body.DescendantNodes()
                    .OfType<InvocationExpressionSyntax>()
                    .Single(call => call.Expression.ToString() == "ReadLine");
                constructor.Model.GetOperation(bodyCall).ShouldBeAssignableTo<IInvocationOperation>()!
                    .Arguments.ShouldBeEmpty();
                var document = StaticDependencyReuseFixture.Document(original, "Consumer.cs");
                var root = (await document.GetSyntaxRootAsync()).ShouldNotBeNull();
                var model = (await document.GetSemanticModelAsync()).ShouldNotBeNull();
                var helperCall = root.DescendantNodes().OfType<InvocationExpressionSyntax>()
                    .Single(call => call.Expression.ToString() == "AtLine");
                helperCall.SpanStart.ShouldBeGreaterThan(constructor.Syntax.Span.End);
                helperCall.ArgumentList.Arguments.ShouldBeEmpty();
                compilerCall = helperCall;
                compilerArgument = model.GetOperation(helperCall)
                    .ShouldBeAssignableTo<IInvocationOperation>()!.Arguments.ShouldHaveSingleItem();
            }
            compilerArgument.IsImplicit.ShouldBeTrue();
            compilerArgument.Parameter.ShouldNotBeNull().Name.ShouldBe("line");
            compilerArgument.Value.ConstantValue.Value.ShouldBe(
                compilerCall.GetLocation().GetLineSpan().StartLinePosition.Line + 1);

            var plan = await new StaticDependencyIntroductionService().PrepareAsync(original, fixture.Request);

            plan.Status.ShouldBe(StaticDependencyPlanStatus.Blocked, name);
            ShouldBlockWith(plan.Sites, ["introduction.compiler-defaults"], "changed document value: " + name);
            plan.Documents.ShouldBeEmpty();
            plan.Closure.ShouldBeEmpty();
            plan.Changes.HasChanges.ShouldBeFalse();
            plan.Changes.ChangedSolution.ShouldBeSameAs(original);
            await fixture.AssertUntouchedAsync();
        }
    }

    [Fact]
    public async Task preserves_compiler_arguments_in_indexers_and_collection_add_without_blocking_delegate_creation()
    {
        var cases = new[]
        {
            (Name: "indexer", Expression: "new Stamp()[0]", Declaration: """
                internal sealed class Stamp
                {
                    internal int this[int index, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0]
                        => line;
                }
                """),
            (Name: "collection Add", Expression: "new Stamp { 7 }.Line", Declaration: """
                internal sealed class Stamp : System.Collections.IEnumerable
                {
                    internal int Line { get; private set; }
                    public void Add(int value, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
                        => Line = line;
                    public System.Collections.IEnumerator GetEnumerator()
                        => System.Array.Empty<int>().GetEnumerator();
                }
                """)
        };

        foreach (var (name, expression, declaration) in cases)
        {
            var forwardSource = CallerLineForward
                .Replace("this(7, AtLine(path))", "this(7, path)", StringComparison.Ordinal)
                .Replace("_ = forwarded;", "_code = " + expression + ";", StringComparison.Ordinal);
            var sources = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["Contracts.cs"] = StaticDependencyReuseFixture.Contracts,
                ["Consumer.cs"] = Root + "\n" + forwardSource + "\n" + declaration,
                ["Consumer.Entry.cs"] = Entry,
                ["Callers.cs"] = Callers
            };
            using var fixture = await CreateAsync(sources: sources);
            var original = fixture.Solution;
            await StaticDependencyReuseFixture.AssertCompilesAsync(original);
            var forward = await ConstructorAsync(original, "Consumer.cs", ForwardId);
            var selectedCall = forward.Syntax.Body.ShouldNotBeNull().DescendantNodes()
                .OfType<InvocationExpressionSyntax>()
                .Single(call => call.ToString() == "System.IO.File.ReadAllText(path)");
            forward.Model.GetOperation(selectedCall).ShouldBeAssignableTo<IInvocationOperation>()!
                .TargetMethod.GetDocumentationCommentId().ShouldBe(SourceId);

            IArgumentOperation compilerArgument;
            SyntaxNode compilerCall;
            if (name == "indexer")
            {
                var access = forward.Syntax.Body.DescendantNodes().OfType<ElementAccessExpressionSyntax>()
                    .Single(node => node.Expression.ToString() == "new Stamp()");
                access.ArgumentList.Arguments.Count.ShouldBe(1);
                compilerCall = access;
                var property = forward.Model.GetOperation(access).ShouldBeAssignableTo<IPropertyReferenceOperation>()!;
                compilerArgument = property.Arguments.Single(argument => argument.Parameter?.Name == "line");
            }
            else
            {
                var creation = forward.Syntax.Body.DescendantNodes().OfType<ObjectCreationExpressionSyntax>()
                    .Single(node => node.Type.ToString() == "Stamp");
                compilerCall = creation.Initializer.ShouldNotBeNull().Expressions.ShouldHaveSingleItem();
                var operation = forward.Model.GetOperation(creation).ShouldBeAssignableTo<IObjectCreationOperation>()!;
                var add = operation.DescendantsAndSelf().OfType<IInvocationOperation>()
                    .Single(invocation => invocation.TargetMethod.Name == "Add");
                compilerArgument = add.Arguments.Single(argument => argument.Parameter?.Name == "line");
            }
            compilerArgument.IsImplicit.ShouldBeTrue(name);
            compilerArgument.ArgumentKind.ShouldBe(ArgumentKind.DefaultValue, name);
            compilerArgument.Value.ConstantValue.Value.ShouldBe(
                compilerCall.GetLocation().GetLineSpan().StartLinePosition.Line + 1, name);

            var plan = await new StaticDependencyIntroductionService().PrepareAsync(original, fixture.Request);

            plan.Status.ShouldBe(StaticDependencyPlanStatus.Blocked, name);
            ShouldBlockWith(plan.Sites, name == "indexer"
                ? ["introduction.compiler-defaults"]
                : ["introduction.compiler-defaults", "introduction.compiler-invocations"],
                "indexer or collection Add: " + name);
            plan.Documents.ShouldBeEmpty();
            plan.Closure.ShouldBeEmpty();
            plan.Changes.HasChanges.ShouldBeFalse();
            plan.Changes.ChangedSolution.ShouldBeSameAs(original);
            await fixture.AssertUntouchedAsync();
        }

        var delegateForward = "using System;\n" + Forward + "\n" + """
            internal static class DelegateHolder
            {
                internal static Action Factory() => new Action(NoOp);
                private static void NoOp() { }
            }
            """;
        using (var fixture = await CreateAsync(overrides: new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["Consumer.Forward.cs"] = delegateForward
        }))
        {
            var original = fixture.Solution;
            await StaticDependencyReuseFixture.AssertCompilesAsync(original);
            var document = StaticDependencyReuseFixture.Document(original, "Consumer.Forward.cs");
            var root = (await document.GetSyntaxRootAsync()).ShouldNotBeNull();
            var model = (await document.GetSemanticModelAsync()).ShouldNotBeNull();
            var creation = root.DescendantNodes().OfType<ObjectCreationExpressionSyntax>()
                .Single(node => node.Type.ToString() == "Action");
            var delegateCreation = model.GetOperation(creation).ShouldBeAssignableTo<IDelegateCreationOperation>()!;
            delegateCreation.DescendantsAndSelf().OfType<IArgumentOperation>()
                .ShouldNotContain(argument => argument.ArgumentKind == ArgumentKind.DefaultValue);
            var forward = await ConstructorAsync(original, "Consumer.Forward.cs", ForwardId);
            var selectedCall = forward.Syntax.Body.ShouldNotBeNull().DescendantNodes()
                .OfType<InvocationExpressionSyntax>()
                .Single(call => call.ToString() == "System.IO.File.ReadAllText(path)");
            forward.Model.GetOperation(selectedCall).ShouldBeAssignableTo<IInvocationOperation>()!
                .TargetMethod.GetDocumentationCommentId().ShouldBe(SourceId);

            var plan = await new StaticDependencyIntroductionService().PrepareAsync(original, fixture.Request);

            plan.Status.ShouldBe(StaticDependencyPlanStatus.Prepared,
                "a delegate creation in an unrelated type has no omitted default to preserve");
            await StaticDependencyReuseFixture.AssertCompilesAsync(plan.Changes.ChangedSolution.ShouldNotBeNull());
            await fixture.AssertUntouchedAsync();
        }
    }

    [Fact]
    public async Task prepares_forwarding_chains_with_array_and_generic_overloads_declared_after_forwarder_and_named_arguments()
    {
        var sources = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["Contracts.cs"] = StaticDependencyReuseFixture.Contracts,
            ["Consumer.A.cs"] = OverloadForwarders,
            ["Consumer.Z.cs"] = OverloadTargets,
            ["Callers.cs"] = OverloadCallers
        };
        using var fixture = await CreateAsync(sources: sources);
        var original = fixture.Solution;
        var originalCompilation = await StaticDependencyReuseFixture.AssertCompilesAsync(original);
        await StaticDependencyReuseFixture.AssertCompleteAsync(original);
        originalCompilation.GetTypeByMetadataName("Fixture.Consumer").ShouldNotBeNull()
            .InstanceConstructors.Length.ShouldBe(7);

        StaticDependencyIntroductionPlan? plan = null;
        await Should.NotThrowAsync(async () =>
        {
            plan = await new StaticDependencyIntroductionService().PrepareAsync(original, fixture.Request);
        });

        var prepared = plan.ShouldNotBeNull();
        prepared.Status.ShouldBe(StaticDependencyPlanStatus.Prepared);
        var candidate = prepared.Changes.ChangedSolution.ShouldNotBeNull();
        var candidateCompilation = await StaticDependencyReuseFixture.AssertCompilesAsync(candidate);
        candidateCompilation.GetTypeByMetadataName("Fixture.Consumer").ShouldNotBeNull()
            .InstanceConstructors.Length.ShouldBe(7);
        prepared.Closure.Count(change => change.Kind == StaticDependencyClosureChangeKind.ConstructorParameter).ShouldBe(7);
        prepared.Closure.Count(change => change.Kind == StaticDependencyClosureChangeKind.ConstructorForwarding).ShouldBe(6);
        prepared.Closure.Count(change => change.Kind == StaticDependencyClosureChangeKind.ConstructorAssignment).ShouldBe(1);
        foreach (var file in OverloadDocumentNames)
        {
            var document = StaticDependencyReuseFixture.Document(candidate, file);
            var root = (await document.GetSyntaxRootAsync()).ShouldNotBeNull();
            var model = (await document.GetSemanticModelAsync()).ShouldNotBeNull();
            foreach (var constructor in root.DescendantNodes().OfType<ConstructorDeclarationSyntax>()
                         .Where(node => node.Initializer is not null))
            {
                var initializer = constructor.Initializer.ShouldNotBeNull();
                var forwarded = initializer.ArgumentList.Arguments.Last();
                forwarded.NameColon.ShouldNotBeNull().Name.Identifier.ValueText.ShouldBe("reader");
                var parameter = model.GetDeclaredSymbol(constructor).ShouldNotBeNull().Parameters[^1];
                var call = model.GetOperation(initializer).ShouldBeAssignableTo<IInvocationOperation>()!;
                var argument = call.Arguments.Last();
                argument.Parameter.ShouldNotBeNull().Ordinal.ShouldBe(call.TargetMethod.Parameters.Length - 1);
                argument.InConversion.IsIdentity.ShouldBeTrue();
                SymbolEqualityComparer.Default.Equals(
                    argument.Value.ShouldBeAssignableTo<IParameterReferenceOperation>()!.Parameter, parameter)
                    .ShouldBeTrue();
            }
        }

        var acquired = await StaticDependencyPreparation.AcquireAsync(original, fixture.Request.Selection,
            fixture.Request.ExpectedSourceFingerprint, CancellationToken.None);
        acquired.Blockers.ShouldBeEmpty();
        var receiver = originalCompilation.GetTypeByMetadataName("Fixture.IReader").ShouldNotBeNull();
        var callerParameters = fixture.Request.Callers.Select(binding =>
            DocumentationCommentId.GetSymbolsForDeclarationId(binding.MethodDocumentationId, originalCompilation)
                .OfType<IMethodSymbol>().ShouldHaveSingleItem().Parameters[binding.ParameterOrdinal]).ToArray();
        var closure = new StaticDependencyIntroductionClosure(acquired.Preparation.ShouldNotBeNull(), fixture.Request, receiver);
        (await closure.AnalyzeAsync(callerParameters, CancellationToken.None)).ShouldBeEmpty();
        var introduced = await closure.IntroduceAsync(original, CancellationToken.None);
        await StaticDependencyReuseFixture.AssertCompilesAsync(introduced);
        (await closure.VerifyAsync(introduced, CancellationToken.None)).Blockers.ShouldBeEmpty();
        foreach (var (oldType, replacementType) in OverloadCorruptions)
        {
            var document = StaticDependencyReuseFixture.Document(introduced, "Consumer.Z.cs");
            var root = (await document.GetSyntaxRootAsync()).ShouldNotBeNull();
            var parameter = root.DescendantNodes().OfType<ConstructorDeclarationSyntax>()
                .Single(node => node.ParameterList.Parameters[0].Type!.ToString() == oldType)
                .ParameterList.Parameters[0];
            var changed = root.ReplaceNode(parameter, parameter.WithType(
                SyntaxFactory.ParseTypeName(replacementType).WithTriviaFrom(parameter.Type.ShouldNotBeNull())));
            var corrupted = introduced.WithDocumentSyntaxRoot(document.Id, changed);
            await StaticDependencyReuseFixture.AssertCompilesAsync(corrupted);

            var verified = await closure.VerifyAsync(corrupted, CancellationToken.None);

            ShouldBlockWith(verified.Blockers, ["introduction.wiring"], $"{oldType} must not rebound to {replacementType}");
            verified.Changes.ShouldBeEmpty();
        }
        await fixture.AssertUntouchedAsync();
    }

    [Fact]
    public async Task preserves_exact_constructor_identity_with_aliased_parameter_types()
    {
        foreach (var leftType in AliasedParameterTypes)
        {
            var rightType = leftType.Replace("Left::", "Right::", StringComparison.Ordinal);
            using (var ambiguous = await CreateAsync(sources: AliasedSources(leftType, rightType),
                       aliasedReferences: true))
            {
                var compilation = await StaticDependencyReuseFixture.AssertCompilesAsync(ambiguous.Solution);
                var consumer = compilation.GetTypeByMetadataName("Fixture.Consumer").ShouldNotBeNull();
                var overloads = consumer.InstanceConstructors
                    .Where(constructor => constructor.Parameters.Length == 1
                        && constructor.Parameters[0].Name == "token").ToArray();
                overloads.Length.ShouldBe(2);
                overloads[0].GetDocumentationCommentId().ShouldBe(overloads[1].GetDocumentationCommentId());
                SymbolEqualityComparer.Default.Equals(overloads[0].Parameters[0].Type, overloads[1].Parameters[0].Type)
                    .ShouldBeFalse("the aliases must resolve to distinct parameter types");

                StaticDependencyIntroductionPlan? plan = null;
                await Should.NotThrowAsync(async () =>
                {
                    plan = await new StaticDependencyIntroductionService().PrepareAsync(
                        ambiguous.Solution, ambiguous.Request);
                });

                var blocked = plan.ShouldNotBeNull();
                blocked.Status.ShouldBe(StaticDependencyPlanStatus.Blocked, leftType);
                ShouldBlockWith(blocked.Sites, ["introduction.constructors"], "aliased constructor identity " + leftType);
                blocked.Documents.ShouldBeEmpty();
                blocked.Closure.ShouldBeEmpty();
                blocked.Changes.HasChanges.ShouldBeFalse();
                blocked.Changes.ChangedSolution.ShouldBeSameAs(ambiguous.Solution);
            }

            using var fixture = await CreateAsync(sources: AliasedSources(leftType), aliasedReferences: true);
            var original = fixture.Solution;
            var originalCompilation = await StaticDependencyReuseFixture.AssertCompilesAsync(original);
            var acquired = await StaticDependencyPreparation.AcquireAsync(original, fixture.Request.Selection,
                fixture.Request.ExpectedSourceFingerprint, CancellationToken.None);
            acquired.Blockers.ShouldBeEmpty();
            var receiver = originalCompilation.GetTypeByMetadataName("Fixture.IReader").ShouldNotBeNull();
            var callerParameters = fixture.Request.Callers.Select(binding =>
                DocumentationCommentId.GetSymbolsForDeclarationId(binding.MethodDocumentationId, originalCompilation)
                    .OfType<IMethodSymbol>().ShouldHaveSingleItem().Parameters[binding.ParameterOrdinal]).ToArray();
            var closure = new StaticDependencyIntroductionClosure(acquired.Preparation.ShouldNotBeNull(), fixture.Request, receiver);
            (await closure.AnalyzeAsync(callerParameters, CancellationToken.None)).ShouldBeEmpty();
            var introduced = await closure.IntroduceAsync(original, CancellationToken.None);
            await StaticDependencyReuseFixture.AssertCompilesAsync(introduced);
            (await closure.VerifyAsync(introduced, CancellationToken.None)).Blockers.ShouldBeEmpty();

            var document = StaticDependencyReuseFixture.Document(introduced, "Consumer.Alias.cs");
            var root = (await document.GetSyntaxRootAsync()).ShouldNotBeNull();
            var forwarder = root.DescendantNodes().OfType<ConstructorDeclarationSyntax>().ShouldHaveSingleItem();
            var parameter = forwarder.ParameterList.Parameters[0];
            var changed = root.ReplaceNode(parameter, parameter.WithType(
                SyntaxFactory.ParseTypeName(rightType).WithTriviaFrom(parameter.Type.ShouldNotBeNull())));
            var corrupted = introduced.WithDocumentSyntaxRoot(document.Id, changed);
            await StaticDependencyReuseFixture.AssertCompilesAsync(corrupted);
            var corruptedDocument = StaticDependencyReuseFixture.Document(corrupted, "Consumer.Alias.cs");
            var corruptedRoot = (await corruptedDocument.GetSyntaxRootAsync()).ShouldNotBeNull();
            var corruptedModel = (await corruptedDocument.GetSemanticModelAsync()).ShouldNotBeNull();
            var corruptedForwarder = corruptedRoot.DescendantNodes().OfType<ConstructorDeclarationSyntax>()
                .ShouldHaveSingleItem();
            var beforeModel = (await document.GetSemanticModelAsync()).ShouldNotBeNull();
            var beforeSymbol = beforeModel.GetDeclaredSymbol(forwarder).ShouldNotBeNull();
            var afterSymbol = corruptedModel.GetDeclaredSymbol(corruptedForwarder).ShouldNotBeNull();
            afterSymbol.GetDocumentationCommentId().ShouldBe(beforeSymbol.GetDocumentationCommentId());
            SymbolEqualityComparer.Default.Equals(afterSymbol.Parameters[0].Type, beforeSymbol.Parameters[0].Type)
                .ShouldBeFalse("the compiling corruption must change the defining assembly");

            var verified = await closure.VerifyAsync(corrupted, CancellationToken.None);

            ShouldBlockWith(verified.Blockers, ["introduction.wiring"], "changed aliased identity " + leftType);
            verified.Changes.ShouldBeEmpty("a changed constructor identity cannot expose partial edits");
        }
    }

    [Fact]
    public async Task rejects_nested_and_unsafe_aliased_constructor_parameter_substitutions()
    {
        string[] leftTypes =
        [
            "System.Collections.Generic.List<Left::Shared.Token>.Enumerator",
            "Left::Shared.Token*",
            "delegate*<Left::Shared.Token,int>"
        ];
        foreach (var leftType in leftTypes)
        {
            var rightType = leftType.Replace("Left::", "Right::", StringComparison.Ordinal);
            using var fixture = await CreateAsync(sources: AliasedSources(leftType, unsafeDeclarations: true),
                aliasedReferences: true, allowUnsafe: true);
            var original = fixture.Solution;
            var originalCompilation = await StaticDependencyReuseFixture.AssertCompilesAsync(original);
            var acquired = await StaticDependencyPreparation.AcquireAsync(original, fixture.Request.Selection,
                fixture.Request.ExpectedSourceFingerprint, CancellationToken.None);
            acquired.Blockers.ShouldBeEmpty();
            var receiver = originalCompilation.GetTypeByMetadataName("Fixture.IReader").ShouldNotBeNull();
            var callerParameters = fixture.Request.Callers.Select(binding =>
                DocumentationCommentId.GetSymbolsForDeclarationId(binding.MethodDocumentationId, originalCompilation)
                    .OfType<IMethodSymbol>().ShouldHaveSingleItem().Parameters[binding.ParameterOrdinal]).ToArray();
            var closure = new StaticDependencyIntroductionClosure(acquired.Preparation.ShouldNotBeNull(), fixture.Request, receiver);
            (await closure.AnalyzeAsync(callerParameters, CancellationToken.None)).ShouldBeEmpty();
            var introduced = await closure.IntroduceAsync(original, CancellationToken.None);
            await StaticDependencyReuseFixture.AssertCompilesAsync(introduced);
            (await closure.VerifyAsync(introduced, CancellationToken.None)).Blockers.ShouldBeEmpty();

            var document = StaticDependencyReuseFixture.Document(introduced, "Consumer.Alias.cs");
            var root = (await document.GetSyntaxRootAsync()).ShouldNotBeNull();
            var forwarder = root.DescendantNodes().OfType<ConstructorDeclarationSyntax>().ShouldHaveSingleItem();
            var parameter = forwarder.ParameterList.Parameters[0];
            var changed = root.ReplaceNode(parameter, parameter.WithType(
                SyntaxFactory.ParseTypeName(rightType).WithTriviaFrom(parameter.Type.ShouldNotBeNull())));
            var corrupted = introduced.WithDocumentSyntaxRoot(document.Id, changed);
            await StaticDependencyReuseFixture.AssertCompilesAsync(corrupted);
            var corruptedDocument = StaticDependencyReuseFixture.Document(corrupted, "Consumer.Alias.cs");
            var corruptedRoot = (await corruptedDocument.GetSyntaxRootAsync()).ShouldNotBeNull();
            var corruptedModel = (await corruptedDocument.GetSemanticModelAsync()).ShouldNotBeNull();
            var corruptedForwarder = corruptedRoot.DescendantNodes().OfType<ConstructorDeclarationSyntax>()
                .ShouldHaveSingleItem();
            var beforeModel = (await document.GetSemanticModelAsync()).ShouldNotBeNull();
            var beforeSymbol = beforeModel.GetDeclaredSymbol(forwarder).ShouldNotBeNull();
            var afterSymbol = corruptedModel.GetDeclaredSymbol(corruptedForwarder).ShouldNotBeNull();
            SymbolEqualityComparer.Default.Equals(afterSymbol.Parameters[0].Type, beforeSymbol.Parameters[0].Type)
                .ShouldBeFalse("the aliased parameter types must bind to distinct assemblies");

            var verified = await closure.VerifyAsync(corrupted, CancellationToken.None);

            ShouldBlockWith(verified.Blockers, ["introduction.wiring"], $"aliased {leftType} must reject substitution with {rightType}");
            verified.Changes.ShouldBeEmpty("an aliased constructor parameter substitution cannot expose partial edits");
        }
    }

    [Fact]
    public async Task prepares_chained_constructors_across_authored_partial_declarations_and_explicit_callers()
    {
        using var fixture = await CreateAsync();
        var original = fixture.Solution;
        var oldCompilation = await StaticDependencyReuseFixture.AssertCompilesAsync(original);
        await StaticDependencyReuseFixture.AssertCompleteAsync(original);
        var oldType = oldCompilation.GetTypeByMetadataName("Fixture.Consumer").ShouldNotBeNull();
        oldType.InstanceConstructors.Select(constructor => constructor.GetDocumentationCommentId()).Order(StringComparer.Ordinal)
            .ShouldBe(OriginalConstructorIds.Order(StringComparer.Ordinal));
        var oldRoot = await ConstructorAsync(original, "Consumer.cs", RootId);
        var oldForward = await ConstructorAsync(original, "Consumer.Forward.cs", ForwardId);
        var oldEmpty = await ConstructorAsync(original, "Consumer.Entry.cs", EmptyId);
        var oldUncalled = await ConstructorAsync(original, "Consumer.Forward.cs", UncalledId);
        var oldCallers = await CreationsAsync(original);
        oldCallers.Select(item => item.Operation.Constructor!.GetDocumentationCommentId())
            .ShouldBe([RootId, ForwardId, EmptyId]);

        var plan = await new StaticDependencyIntroductionService().PrepareAsync(original, fixture.Request);

        plan.Status.ShouldBe(StaticDependencyPlanStatus.Prepared,
            "one rooted this(...) chain across authored partial declarations must prepare as one atomic change");
        var candidate = plan.Changes.ChangedSolution.ShouldNotBeNull();
        candidate.ShouldNotBeSameAs(original);
        await StaticDependencyReuseFixture.AssertCompilesAsync(candidate);
        plan.Changes.HasChanges.ShouldBeTrue();
        plan.Changes.NewFiles.ShouldBeEmpty();
        plan.Changes.DeletedFiles.ShouldBeEmpty();
        plan.Documents.Select(change => change.Path)
            .ShouldBe(ChangedDocumentNames.Select(fixture.PathFor).Order(StringComparer.Ordinal));

        var newCompilation = (await candidate.Projects.Single().GetCompilationAsync()).ShouldNotBeNull();
        var newType = newCompilation.GetTypeByMetadataName("Fixture.Consumer").ShouldNotBeNull();
        var field = newType.GetMembers("_reader").OfType<IFieldSymbol>().ShouldHaveSingleItem();
        field.IsReadOnly.ShouldBeTrue();
        field.DeclaredAccessibility.ShouldBe(Accessibility.Private);
        field.Type.GetDocumentationCommentId().ShouldBe("T:Fixture.IReader");
        field.DeclaringSyntaxReferences.ShouldHaveSingleItem().SyntaxTree.FilePath.ShouldBe(fixture.PathFor("Consumer.cs"));
        var newRoot = await ConstructorAsync(candidate, "Consumer.cs", "M:Fixture.Consumer.#ctor(System.Int32,System.String,Fixture.IReader)");
        var newForward = await ConstructorAsync(candidate, "Consumer.Forward.cs", "M:Fixture.Consumer.#ctor(System.String,Fixture.IReader)");
        var newEmpty = await ConstructorAsync(candidate, "Consumer.Entry.cs", "M:Fixture.Consumer.#ctor(Fixture.IReader)");
        var newUncalled = await ConstructorAsync(candidate, "Consumer.Forward.cs", "M:Fixture.Consumer.#ctor(System.Boolean,Fixture.IReader)");
        newRoot.Syntax.ParameterList.Parameters.Count.ShouldBe(3);
        newRoot.Syntax.Initializer.ShouldBeNull();
        newRoot.Syntax.Body!.Statements.Count.ShouldBe(oldRoot.Syntax.Body!.Statements.Count + 1);
        var assignment = newRoot.Model.GetOperation(newRoot.Syntax.Body!.Statements[0])
            .ShouldBeAssignableTo<IExpressionStatementOperation>()!.Operation
            .ShouldBeAssignableTo<ISimpleAssignmentOperation>()!;
        SymbolEqualityComparer.Default.Equals(assignment.Target.ShouldBeAssignableTo<IFieldReferenceOperation>()!.Field, field)
            .ShouldBeTrue();
        assignment.Value.ShouldBeAssignableTo<IParameterReferenceOperation>()!.Parameter.Ordinal.ShouldBe(2);
        foreach (var (before, after, targetId) in new[]
        {
            (oldForward, newForward, "M:Fixture.Consumer.#ctor(System.Int32,System.String,Fixture.IReader)"),
            (oldEmpty, newEmpty, "M:Fixture.Consumer.#ctor(System.String,Fixture.IReader)"),
            (oldUncalled, newUncalled, "M:Fixture.Consumer.#ctor(System.String,Fixture.IReader)")
        })
        {
            after.Syntax.ParameterList.Parameters.Count.ShouldBe(before.Syntax.ParameterList.Parameters.Count + 1);
            after.Syntax.Body!.Statements.Count.ShouldBe(before.Syntax.Body!.Statements.Count,
                "forwarding bodies must not duplicate the root assignment");
            after.Syntax.Body!.DescendantNodes().OfType<AssignmentExpressionSyntax>()
                .ShouldNotContain(node => node.Left.ToString() == "this._reader");
            var initializer = after.Syntax.Initializer.ShouldNotBeNull();
            after.Model.GetSymbolInfo(initializer).Symbol.ShouldNotBeNull().GetDocumentationCommentId().ShouldBe(targetId);
            var beforeInitializer = before.Syntax.Initializer.ShouldNotBeNull();
            initializer.ArgumentList.Arguments.Count.ShouldBe(beforeInitializer.ArgumentList.Arguments.Count + 1);
            initializer.ArgumentList.Arguments.Take(beforeInitializer.ArgumentList.Arguments.Count)
                .Select(argument => argument.ToString())
                .ShouldBe(beforeInitializer.ArgumentList.Arguments.Select(argument => argument.ToString()));
            var forwarded = after.Model.GetOperation(initializer.ArgumentList.Arguments.Last().Expression)
                .ShouldBeAssignableTo<IParameterReferenceOperation>()!;
            forwarded.Parameter.Name.ShouldBe("reader");
            forwarded.Parameter.Ordinal.ShouldBe(after.Syntax.ParameterList.Parameters.Count - 1);
        }
        var oldForwardCall = oldForward.Syntax.Body!.DescendantNodes().OfType<InvocationExpressionSyntax>()
            .Single(call => call.ToString() == "System.IO.File.ReadAllText(path)");
        var newForwardCall = newForward.Syntax.Body!.DescendantNodes().OfType<InvocationExpressionSyntax>()
            .Single(call => call.ToString() == "this._reader.ReadAllText(path)");
        oldForward.Model.GetOperation(oldForwardCall).ShouldBeAssignableTo<IInvocationOperation>()!
            .TargetMethod.GetDocumentationCommentId().ShouldBe(SourceId);
        newForward.Model.GetOperation(newForwardCall).ShouldBeAssignableTo<IInvocationOperation>()!
            .TargetMethod.GetDocumentationCommentId().ShouldBe(TargetId);

        var newCallers = await CreationsAsync(candidate);
        newCallers.Length.ShouldBe(oldCallers.Length);
        foreach (var (index, oldCreation, newCreation) in oldCallers.Zip(newCallers,
                     (before, after) => (before, after)).Select((pair, index) => (index, pair.before, pair.after)))
        {
            newCreation.Operation.Constructor!.GetDocumentationCommentId().ShouldBe(CandidateCallerTargets[index]);
            newCreation.Operation.Arguments.Length.ShouldBe(oldCreation.Operation.Arguments.Length + 1);
            newCreation.Operation.Arguments.Take(oldCreation.Operation.Arguments.Length)
                .Select(argument => (argument.Parameter!.Ordinal, argument.Syntax.ToString()))
                .ShouldBe(oldCreation.Operation.Arguments.Select(argument => (argument.Parameter!.Ordinal, argument.Syntax.ToString())));
            var passed = newCreation.Operation.Arguments.Last().Value.ShouldBeAssignableTo<IParameterReferenceOperation>()!;
            passed.Parameter.Name.ShouldBe(CallerReaderNames[index]);
            newCreation.Operation.Arguments.Last().Parameter!.Ordinal.ShouldBe(oldCreation.Operation.Arguments.Length);
        }
        var forwarding = plan.Closure.Where(change => change.Kind == StaticDependencyClosureChangeKind.ConstructorForwarding).ToArray();
        forwarding.Select(change => (change.Path, change.SpanStart, change.SpanLength)).ShouldBe(
            new[] { oldEmpty.Syntax.Initializer!, oldForward.Syntax.Initializer!, oldUncalled.Syntax.Initializer! }
                .OrderBy(node => node.SyntaxTree.FilePath, StringComparer.Ordinal).ThenBy(node => node.SpanStart)
                .Select(node => (node.SyntaxTree.FilePath, node.SpanStart, node.Span.Length)));
        const string uncalledCandidateId = "M:Fixture.Consumer.#ctor(System.Boolean,Fixture.IReader)";
        var constructors = new[]
        {
            (Before: oldRoot, OriginalId: RootId, CandidateId: CandidateCallerTargets[0]),
            (Before: oldForward, OriginalId: ForwardId, CandidateId: CandidateCallerTargets[1]),
            (Before: oldEmpty, OriginalId: EmptyId, CandidateId: CandidateCallerTargets[2]),
            (Before: oldUncalled, OriginalId: UncalledId, CandidateId: uncalledCandidateId)
        };
        ClosureRecords(plan, StaticDependencyClosureChangeKind.ConstructorForwarding).ShouldBe(Ordered(constructors
            .Skip(1).Select(item => (item.Before.Syntax.SyntaxTree.FilePath, item.Before.Syntax.Initializer!.SpanStart,
                (string?)item.OriginalId, item.CandidateId))));
        ClosureRecords(plan, StaticDependencyClosureChangeKind.ConstructorParameter).ShouldBe(Ordered(constructors
            .Select(item => (item.Before.Syntax.SyntaxTree.FilePath, item.Before.Syntax.SpanStart,
                (string?)item.OriginalId, item.CandidateId))));
        ClosureRecords(plan, StaticDependencyClosureChangeKind.ConstructorAssignment).ShouldBe(
            [(oldRoot.Syntax.SyntaxTree.FilePath, oldRoot.Syntax.SpanStart, (string?)RootId, CandidateCallerTargets[0])]);
        ClosureRecords(plan, StaticDependencyClosureChangeKind.ConstructionArgument).ShouldBe(Ordered(oldCallers
            .Select((item, index) => (item.Syntax.SyntaxTree.FilePath, item.Syntax.SpanStart,
                item.Operation.Constructor!.GetDocumentationCommentId(), CandidateCallerTargets[index]))));
        ClosureRecords(plan, StaticDependencyClosureChangeKind.Field).ShouldBe(
            [(oldRoot.Syntax.SyntaxTree.FilePath, oldRoot.Syntax.Parent!.SpanStart, (string?)null, "F:Fixture.Consumer._reader")]);
        var oldRootCall = oldRoot.Syntax.Body!.DescendantNodes().OfType<InvocationExpressionSyntax>()
            .Single(call => call.Expression.ToString() == "FileAlias.ReadAllText");
        ClosureRecords(plan, StaticDependencyClosureChangeKind.MappedCall).ShouldBe(Ordered(
        [
            (oldRootCall.SyntaxTree.FilePath, oldRootCall.SpanStart, SourceId, TargetId),
            (oldForwardCall.SyntaxTree.FilePath, oldForwardCall.SpanStart, SourceId, TargetId)
        ]));
        plan.Closure.Count.ShouldBe(1 + 4 + 1 + 3 + 3 + 2,
            "field, parameters, assignment, forwarding, construction arguments and mapped calls");
        await fixture.AssertUntouchedAsync();
        await AssertRefusalsAsync();
        await AssertCorruptionsAsync();
    }

    private static async Task AssertRefusalsAsync()
    {
        foreach (var (caseName, kinds) in RefusalCases)
        {
            var overrides = new Dictionary<string, string>(StringComparer.Ordinal);
            switch (caseName)
            {
                case "multiple-roots":
                    overrides["Consumer.Forward.cs"] = Forward.Replace(": this(7, path)", "", StringComparison.Ordinal);
                    break;
                case "explicit-base":
                    overrides["Consumer.cs"] = Root.Replace("Consumer(int code, string path)",
                        "Consumer(int code, string path) : base()", StringComparison.Ordinal);
                    break;
                case "expression-body":
                    overrides["Consumer.Forward.cs"] = Forward.Replace("internal Consumer(bool flag) : this(flag ? \"yes\" : \"no\")\n    {\n    }",
                        "internal Consumer(bool flag) : this(flag ? \"yes\" : \"no\") => _ = flag;", StringComparison.Ordinal);
                    break;
                case "optional":
                    overrides["Consumer.Forward.cs"] = Forward.Replace("Consumer(bool flag)", "Consumer(bool flag = false)", StringComparison.Ordinal);
                    break;
                case "params":
                    overrides["Consumer.Forward.cs"] = Forward.Replace("Consumer(bool flag)", "Consumer(params bool[] flags)", StringComparison.Ordinal)
                        .Replace("flag ?", "flags.Length > 0 ?", StringComparison.Ordinal);
                    break;
                case "ref":
                    overrides["Consumer.Forward.cs"] = Forward.Replace("Consumer(bool flag)", "Consumer(ref bool flag)", StringComparison.Ordinal);
                    break;
                case "attributed":
                    overrides["Consumer.Forward.cs"] = Forward.Replace("internal Consumer(bool flag)",
                        "[System.Obsolete] internal Consumer(bool flag)", StringComparison.Ordinal);
                    break;
                case "partial":
                    overrides["Consumer.Forward.cs"] = Forward.Replace("internal Consumer(bool flag) : this(flag ? \"yes\" : \"no\")\n    {\n    }",
                        "internal partial Consumer(bool flag);", StringComparison.Ordinal);
                    overrides["Consumer.Entry.cs"] = Entry.Replace("internal Consumer()", "internal partial Consumer(bool flag) : this(flag ? \"yes\" : \"no\") { }\n    internal Consumer()", StringComparison.Ordinal);
                    break;
                case "parameter-collision":
                    overrides["Consumer.Forward.cs"] = Forward.Replace("Consumer(bool flag)", "Consumer(bool reader)", StringComparison.Ordinal)
                        .Replace("flag ?", "reader ?", StringComparison.Ordinal);
                    break;
                case "local-collision":
                    overrides["Consumer.Forward.cs"] = Forward.Replace("var forwarded =", "var reader = path;\n        var forwarded =", StringComparison.Ordinal);
                    break;
                case "deferred-capture":
                    overrides["Consumer.Forward.cs"] = Forward.Replace("var forwarded =",
                        "System.Func<string> later = () => _initial;\n        _ = later;\n        var forwarded =", StringComparison.Ordinal);
                    break;
                case "iterator-local-function-capture":
                    overrides["Consumer.Forward.cs"] = Forward.Replace("var forwarded =",
                        "System.Collections.Generic.IEnumerable<string> Later() { yield return _initial; }\n        var later = Later();\n        _ = later;\n        var forwarded =", StringComparison.Ordinal);
                    break;
                case "state-machine-capture":
                    overrides["Consumer.Forward.cs"] = Forward.Replace("    internal Consumer(bool flag)",
                        "    private System.Collections.Generic.IEnumerable<string> Later() { yield return _initial; }\n    internal Consumer(bool flag)",
                        StringComparison.Ordinal);
                    break;
                case "static-constructor":
                    overrides["Consumer.Forward.cs"] = Forward.Replace("    internal Consumer(bool flag)",
                        "    static Consumer() { }\n    internal Consumer(bool flag)", StringComparison.Ordinal);
                    break;
                case "in":
                    overrides["Consumer.Forward.cs"] = Forward.Replace("Consumer(bool flag)", "Consumer(in bool flag)", StringComparison.Ordinal);
                    break;
                case "out":
                    overrides["Consumer.Forward.cs"] = Forward.Replace("Consumer(bool flag) : this(flag ? \"yes\" : \"no\")\n    {\n    }",
                        "Consumer(out bool flag) : this(\"no\")\n    {\n        flag = false;\n    }", StringComparison.Ordinal);
                    break;
                case "arglist":
                    overrides["Consumer.Forward.cs"] = Forward.Replace("Consumer(bool flag)", "Consumer(bool flag, __arglist)", StringComparison.Ordinal);
                    break;
                case "selected-in-initializer":
                    overrides["Consumer.Forward.cs"] = Forward.Replace("this(7, path)",
                        "this(7, System.IO.File.ReadAllText(path))", StringComparison.Ordinal);
                    break;
                case "cycle":
                    overrides["Consumer.cs"] = Root.Replace("Consumer(int code, string path)",
                        "Consumer(int code, string path) : this(path)", StringComparison.Ordinal);
                    break;
            }
            using var fixture = await CreateAsync(overrides, caseName == "cycle" ? LanguageVersion.CSharp12 :
                caseName == "partial" ? LanguageVersion.Preview : LanguageVersion.CSharp12,
                requireComplete: caseName != "cycle", requireCompilation: caseName != "cycle");
            var request = caseName == "unbound-caller"
                ? fixture.Request with { Callers = fixture.Request.Callers.Take(2).ToArray() }
                : fixture.Request;
            if (caseName == "cycle")
            {
                var completeness = await WorkspaceCompleteness.AssessSemanticAsync(fixture.Solution, CancellationToken.None);
                completeness.State.ShouldBe(WorkspaceCompletenessState.Partial,
                    "CS0768 makes cyclic constructor source incomplete before planning");
            }

            var plan = await new StaticDependencyIntroductionService().PrepareAsync(fixture.Solution, request);

            plan.Status.ShouldBe(StaticDependencyPlanStatus.Blocked, caseName);
            ShouldBlockWith(plan.Sites, kinds, "refusal " + caseName);
            plan.Documents.ShouldBeEmpty();
            plan.Closure.ShouldBeEmpty();
            plan.Changes.HasChanges.ShouldBeFalse();
            plan.Changes.ChangedSolution.ShouldBeSameAs(fixture.Solution);
            await fixture.AssertUntouchedAsync();
        }
    }

    private static async Task AssertCorruptionsAsync()
    {
        foreach (var (corruption, kinds) in CorruptionCases)
        {
            using var fixture = await CreateAsync();
            var original = fixture.Solution;
            var compilation = await StaticDependencyReuseFixture.AssertCompilesAsync(original);
            var acquired = await StaticDependencyPreparation.AcquireAsync(original, fixture.Request.Selection,
                fixture.Request.ExpectedSourceFingerprint, CancellationToken.None);
            acquired.Blockers.ShouldBeEmpty();
            var receiver = compilation.GetTypeByMetadataName("Fixture.IReader").ShouldNotBeNull();
            var parameters = fixture.Request.Callers.Select(binding =>
                DocumentationCommentId.GetSymbolsForDeclarationId(binding.MethodDocumentationId, compilation)
                    .OfType<IMethodSymbol>().ShouldHaveSingleItem().Parameters[binding.ParameterOrdinal]).ToArray();
            var closure = new StaticDependencyIntroductionClosure(acquired.Preparation.ShouldNotBeNull(), fixture.Request, receiver);
            (await closure.AnalyzeAsync(parameters, CancellationToken.None)).ShouldBeEmpty();
            var introduced = await closure.IntroduceAsync(original, CancellationToken.None);
            await StaticDependencyReuseFixture.AssertCompilesAsync(introduced);
            var verified = await closure.VerifyAsync(introduced, CancellationToken.None);
            verified.Blockers.ShouldBeEmpty();

            var file = corruption == "null-forwarded-reader" ? "Consumer.Entry.cs"
                : corruption == "wrong-caller-overload" ? "Callers.cs" : "Consumer.Forward.cs";
            var document = StaticDependencyReuseFixture.Document(introduced, file);
            var root = (await document.GetSyntaxRootAsync()).ShouldNotBeNull();
            SyntaxNode changed;
            if (corruption == "null-forwarded-reader")
            {
                var initializer = root.DescendantNodes().OfType<ConstructorDeclarationSyntax>()
                    .Single(constructor => constructor.ParameterList.Parameters.Count == 1).Initializer.ShouldNotBeNull();
                var argument = initializer.ArgumentList.Arguments.Last();
                changed = root.ReplaceNode(argument, argument.WithExpression(
                    SyntaxFactory.LiteralExpression(SyntaxKind.NullLiteralExpression)));
            }
            else if (corruption == "altered-initializer-argument")
            {
                var initializer = root.DescendantNodes().OfType<ConstructorDeclarationSyntax>()
                    .Single(constructor => constructor.ParameterList.Parameters.Count == 2
                        && constructor.ParameterList.Parameters[0].Type!.ToString() == "string").Initializer.ShouldNotBeNull();
                var argument = initializer.ArgumentList.Arguments[0];
                changed = root.ReplaceNode(argument, argument.WithExpression(
                    SyntaxFactory.LiteralExpression(SyntaxKind.NumericLiteralExpression, SyntaxFactory.Literal(8))));
            }
            else if (corruption == "duplicate-forwarding-assignment")
            {
                var constructor = root.DescendantNodes().OfType<ConstructorDeclarationSyntax>()
                    .Single(node => node.ParameterList.Parameters.Count == 2
                        && node.ParameterList.Parameters[0].Type!.ToString() == "string");
                var assignment = SyntaxFactory.ParseStatement("this._reader = reader;");
                changed = root.ReplaceNode(constructor, constructor.WithBody(constructor.Body.ShouldNotBeNull()
                    .WithStatements(constructor.Body!.Statements.Insert(0, assignment))));
            }
            else if (corruption == "extra-constructor-parameter")
            {
                var constructor = root.DescendantNodes().OfType<ConstructorDeclarationSyntax>()
                    .Single(node => node.ParameterList.Parameters.Count == 2
                        && node.ParameterList.Parameters[0].Type!.ToString() == "bool");
                var extra = SyntaxFactory.Parameter(SyntaxFactory.Identifier("extra"))
                    .WithType(SyntaxFactory.PredefinedType(SyntaxFactory.Token(SyntaxKind.IntKeyword))
                        .WithTrailingTrivia(SyntaxFactory.Space))
                    .WithDefault(SyntaxFactory.EqualsValueClause(
                        SyntaxFactory.LiteralExpression(SyntaxKind.NumericLiteralExpression, SyntaxFactory.Literal(0))))
                    .WithLeadingTrivia(SyntaxFactory.Space);
                changed = root.ReplaceNode(constructor,
                    constructor.WithParameterList(constructor.ParameterList.AddParameters(extra)));
            }
            else
            {
                var creation = root.DescendantNodes().OfType<ObjectCreationExpressionSyntax>()
                    .Single(node => node.ArgumentList!.Arguments.Any(argument => argument.NameColon?.Name.Identifier.ValueText == "path")
                        && node.ArgumentList.Arguments.Count == 2);
                var argument = creation.ArgumentList!.Arguments[0];
                changed = root.ReplaceNode(argument, argument.WithNameColon(
                    SyntaxFactory.NameColon(SyntaxFactory.IdentifierName("flag"))).WithExpression(
                    SyntaxFactory.LiteralExpression(SyntaxKind.TrueLiteralExpression)));
            }
            var corrupted = introduced.WithDocumentSyntaxRoot(document.Id, changed);
            await StaticDependencyReuseFixture.AssertCompilesAsync(corrupted);

            var result = await closure.VerifyAsync(corrupted, CancellationToken.None);

            ShouldBlockWith(result.Blockers, kinds, "corruption " + corruption);
            result.Changes.ShouldBeEmpty("a corrupted constructor closure cannot expose partial edits");
            result.Blockers.ShouldAllBe(blocker => blocker.Disposition == StaticDependencySiteDisposition.Blocked);
            await fixture.AssertUntouchedAsync();
        }
    }

    [Fact]
    public async Task rejects_forwarding_body_reference_escape_of_introduced_reader()
    {
        using var fixture = await CreateAsync();
        var original = fixture.Solution;
        var compilation = await StaticDependencyReuseFixture.AssertCompilesAsync(original);
        var acquired = await StaticDependencyPreparation.AcquireAsync(original, fixture.Request.Selection,
            fixture.Request.ExpectedSourceFingerprint, CancellationToken.None);
        acquired.Blockers.ShouldBeEmpty();
        var receiver = compilation.GetTypeByMetadataName("Fixture.IReader").ShouldNotBeNull();
        var parameters = fixture.Request.Callers.Select(binding =>
            DocumentationCommentId.GetSymbolsForDeclarationId(binding.MethodDocumentationId, compilation)
                .OfType<IMethodSymbol>().ShouldHaveSingleItem().Parameters[binding.ParameterOrdinal]).ToArray();
        var closure = new StaticDependencyIntroductionClosure(acquired.Preparation.ShouldNotBeNull(), fixture.Request, receiver);
        (await closure.AnalyzeAsync(parameters, CancellationToken.None)).ShouldBeEmpty();
        var introduced = await closure.IntroduceAsync(original, CancellationToken.None);
        await StaticDependencyReuseFixture.AssertCompilesAsync(introduced);
        (await closure.VerifyAsync(introduced, CancellationToken.None)).Blockers.ShouldBeEmpty();

        var document = StaticDependencyReuseFixture.Document(introduced, "Consumer.Forward.cs");
        var root = (await document.GetSyntaxRootAsync()).ShouldNotBeNull();
        var constructor = root.DescendantNodes().OfType<ConstructorDeclarationSyntax>()
            .Single(node => node.ParameterList.Parameters[0].Type!.ToString() == "string");
        var body = constructor.Body.ShouldNotBeNull();
        body.Statements.Count.ShouldBe(2);
        var escaped = SyntaxFactory.ParseStatement(
            "_ = System.Threading.Interlocked.Exchange(ref this._reader, null!);");
        var changedBody = body.WithStatements(body.Statements.Replace(body.Statements[1], escaped));
        changedBody.Statements.Count.ShouldBe(body.Statements.Count);
        var corrupted = introduced.WithDocumentSyntaxRoot(document.Id,
            root.ReplaceNode(constructor, constructor.WithBody(changedBody)));
        await StaticDependencyReuseFixture.AssertCompilesAsync(corrupted);

        var result = await closure.VerifyAsync(corrupted, CancellationToken.None);

        // Passing by ref needs a call, and the original body has no call at that position, so the
        // body-argument comparison also refuses it, anchored at the original body.
        ShouldBlockWith(result.Blockers, ["introduction.compiler-arguments", "introduction.forwarding", "introduction.reader-use"], "a forwarding constructor may not pass the introduced reader field by ref");
        var forwardDocument = StaticDependencyReuseFixture.Document(original, "Consumer.Forward.cs");
        var originalBody = (await forwardDocument.GetSyntaxRootAsync()).ShouldNotBeNull().DescendantNodes()
            .OfType<ConstructorDeclarationSyntax>()
            .Single(node => node.ParameterList.Parameters[0].Type!.ToString() == "string").Body.ShouldNotBeNull();
        result.Blockers.ShouldContain(site => site.Code ==
            $"introduction.compiler-arguments:{forwardDocument.FilePath}:{originalBody.SpanStart}");
        result.Changes.ShouldBeEmpty("a rejected candidate cannot expose partial edits");
        await fixture.AssertUntouchedAsync();
    }

    [Fact]
    public async Task rejects_forwarding_body_deconstruction_write_to_introduced_reader()
    {
        using var fixture = await CreateAsync();
        var original = fixture.Solution;
        var compilation = await StaticDependencyReuseFixture.AssertCompilesAsync(original);
        var acquired = await StaticDependencyPreparation.AcquireAsync(original, fixture.Request.Selection,
            fixture.Request.ExpectedSourceFingerprint, CancellationToken.None);
        acquired.Blockers.ShouldBeEmpty();
        var receiver = compilation.GetTypeByMetadataName("Fixture.IReader").ShouldNotBeNull();
        var parameters = fixture.Request.Callers.Select(binding =>
            DocumentationCommentId.GetSymbolsForDeclarationId(binding.MethodDocumentationId, compilation)
                .OfType<IMethodSymbol>().ShouldHaveSingleItem().Parameters[binding.ParameterOrdinal]).ToArray();
        var closure = new StaticDependencyIntroductionClosure(acquired.Preparation.ShouldNotBeNull(), fixture.Request, receiver);
        (await closure.AnalyzeAsync(parameters, CancellationToken.None)).ShouldBeEmpty();
        var introduced = await closure.IntroduceAsync(original, CancellationToken.None);
        await StaticDependencyReuseFixture.AssertCompilesAsync(introduced);
        (await closure.VerifyAsync(introduced, CancellationToken.None)).Blockers.ShouldBeEmpty();

        var document = StaticDependencyReuseFixture.Document(introduced, "Consumer.Forward.cs");
        var root = (await document.GetSyntaxRootAsync()).ShouldNotBeNull();
        var constructor = root.DescendantNodes().OfType<ConstructorDeclarationSyntax>()
            .Single(node => node.ParameterList.Parameters[0].Type!.ToString() == "string");
        var body = constructor.Body.ShouldNotBeNull();
        body.Statements.Count.ShouldBe(2);
        var deconstruction = SyntaxFactory.ParseStatement("(this._reader, _) = ((IReader)null!, 0);");
        var changedBody = body.WithStatements(body.Statements.Replace(body.Statements[1], deconstruction));
        changedBody.Statements.Count.ShouldBe(body.Statements.Count);
        var corrupted = introduced.WithDocumentSyntaxRoot(document.Id,
            root.ReplaceNode(constructor, constructor.WithBody(changedBody)));
        var corruptedCompilation = await StaticDependencyReuseFixture.AssertCompilesAsync(corrupted);
        var corruptedDocument = StaticDependencyReuseFixture.Document(corrupted, "Consumer.Forward.cs");
        var corruptedRoot = (await corruptedDocument.GetSyntaxRootAsync()).ShouldNotBeNull();
        var corruptedModel = (await corruptedDocument.GetSemanticModelAsync()).ShouldNotBeNull();
        var target = corruptedRoot.DescendantNodes().OfType<AssignmentExpressionSyntax>()
            .Single(node => node.Left is TupleExpressionSyntax).Left.DescendantNodes()
            .OfType<MemberAccessExpressionSyntax>().ShouldHaveSingleItem();
        var introducedField = corruptedCompilation.GetTypeByMetadataName("Fixture.Consumer").ShouldNotBeNull()
            .GetMembers("_reader").OfType<IFieldSymbol>().ShouldHaveSingleItem();
        SymbolEqualityComparer.Default.Equals(corruptedModel.GetSymbolInfo(target).Symbol, introducedField)
            .ShouldBeTrue("the deconstruction must write the introduced reader field");

        var result = await closure.VerifyAsync(corrupted, CancellationToken.None);

        ShouldBlockWith(result.Blockers, ["introduction.forwarding", "introduction.reader-use"], "deconstruction in a forwarding body must block reader field writes");
        result.Blockers.ShouldAllBe(blocker => blocker.Disposition == StaticDependencySiteDisposition.Blocked);
        result.Changes.ShouldBeEmpty("a rejected candidate cannot expose partial edits");
        await fixture.AssertUntouchedAsync();
    }

    [Fact]
    public async Task rejects_unapproved_reader_field_uses_in_root_and_forwarders()
    {
        const string classContracts = """
            namespace Fixture;
            internal sealed class IReader
            {
                public string ReadAllText(string path) => System.IO.File.ReadAllText(path);
                public static IReader operator ++(IReader value) => null!;
            }
            """;
        foreach (var (name, file, statement, useClass, allowUnsafe) in new[]
        {
            ("root repeat assignment", "Consumer.cs", "this._reader = null!;", false, false),
            ("forwarding increment", "Consumer.Forward.cs", "this._reader++;", true, false),
            ("forwarding address escape", "Consumer.Forward.cs",
                "unsafe { fixed (IReader* address = &this._reader) { *address = null; } }", true, true)
        })
        {
            var overrides = useClass ? new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["Contracts.cs"] = classContracts
            } : null;
            using var fixture = await CreateAsync(overrides: overrides, allowUnsafe: allowUnsafe);
            var original = fixture.Solution;
            var compilation = await StaticDependencyReuseFixture.AssertCompilesAsync(original);
            var plan = await new StaticDependencyIntroductionService().PrepareAsync(original, fixture.Request);
            plan.Status.ShouldBe(StaticDependencyPlanStatus.Prepared, name);
            var candidate = plan.Changes.ChangedSolution.ShouldNotBeNull();
            await StaticDependencyReuseFixture.AssertCompilesAsync(candidate);
            foreach (var mappedFile in new[] { "Consumer.cs", "Consumer.Forward.cs" })
            {
                var mappedDocument = StaticDependencyReuseFixture.Document(candidate, mappedFile);
                var mappedRoot = (await mappedDocument.GetSyntaxRootAsync()).ShouldNotBeNull();
                var mappedModel = (await mappedDocument.GetSemanticModelAsync()).ShouldNotBeNull();
                var mappedCall = mappedRoot.DescendantNodes().OfType<InvocationExpressionSyntax>()
                    .Single(call => call.Expression.ToString() == "this._reader.ReadAllText");
                var invocation = mappedModel.GetOperation(mappedCall).ShouldBeAssignableTo<IInvocationOperation>()!;
                invocation.TargetMethod.GetDocumentationCommentId().ShouldBe(TargetId, name);
                invocation.Instance.ShouldBeAssignableTo<IFieldReferenceOperation>()!
                    .Field.Name.ShouldBe("_reader", name);
            }

            var acquired = await StaticDependencyPreparation.AcquireAsync(original, fixture.Request.Selection,
                fixture.Request.ExpectedSourceFingerprint, CancellationToken.None);
            acquired.Blockers.ShouldBeEmpty();
            var receiver = compilation.GetTypeByMetadataName("Fixture.IReader").ShouldNotBeNull();
            var parameters = fixture.Request.Callers.Select(binding =>
                DocumentationCommentId.GetSymbolsForDeclarationId(binding.MethodDocumentationId, compilation)
                    .OfType<IMethodSymbol>().ShouldHaveSingleItem().Parameters[binding.ParameterOrdinal]).ToArray();
            var closure = new StaticDependencyIntroductionClosure(acquired.Preparation.ShouldNotBeNull(), fixture.Request, receiver);
            (await closure.AnalyzeAsync(parameters, CancellationToken.None)).ShouldBeEmpty();
            var introduced = await closure.IntroduceAsync(original, CancellationToken.None);
            await StaticDependencyReuseFixture.AssertCompilesAsync(introduced);
            (await closure.VerifyAsync(introduced, CancellationToken.None)).Blockers.ShouldBeEmpty();

            var document = StaticDependencyReuseFixture.Document(introduced, file);
            var root = (await document.GetSyntaxRootAsync()).ShouldNotBeNull();
            var constructor = root.DescendantNodes().OfType<ConstructorDeclarationSyntax>()
                .Single(node => file == "Consumer.cs" || node.ParameterList.Parameters[0].Type!.ToString() == "string");
            var body = constructor.Body.ShouldNotBeNull();
            body.Statements.Count.ShouldBe(file == "Consumer.cs" ? 3 : 2);
            if (file == "Consumer.cs")
                body.Statements[0].ToString().ShouldBe("this._reader = reader;");
            var corruptedBody = body.WithStatements(body.Statements.Replace(body.Statements[1],
                SyntaxFactory.ParseStatement(statement)));
            var corrupted = introduced.WithDocumentSyntaxRoot(document.Id,
                root.ReplaceNode(constructor, constructor.WithBody(corruptedBody)));
            var corruptedCompilation = await StaticDependencyReuseFixture.AssertCompilesAsync(corrupted);
            if (allowUnsafe)
                corruptedCompilation.GetDiagnostics().ShouldContain(diagnostic => diagnostic.Id == "CS8500");

            var result = await closure.VerifyAsync(corrupted, CancellationToken.None);

            ShouldBlockWith(result.Blockers, ["introduction.reader-use"], "reader field use must block " + name);
            result.Changes.ShouldBeEmpty("reader field corruption cannot expose partial changes");
            await fixture.AssertUntouchedAsync();
        }
    }

    [Fact]
    public async Task rejects_unapproved_reader_field_initializer_and_unselected_mapped_call()
    {
        const string contracts = """
            namespace Fixture;
            internal class IReader
            {
                public string ReadAllText(string path) => System.IO.File.ReadAllText(path);
            }
            internal sealed class CountingReader : IReader
            {
                internal static int ConstructorCalls;
                internal CountingReader() { ConstructorCalls++; }
            }
            """;
        var entry = Entry.Replace(
            "internal string Read(string path) => _initial + _code + path;",
            "private static string Existing(string path) => path;\n    internal string Read(string path) => _initial + _code + Existing(path);",
            StringComparison.Ordinal);
        using var fixture = await CreateAsync(overrides: new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["Contracts.cs"] = contracts,
            ["Consumer.Entry.cs"] = entry
        });
        var original = fixture.Solution;
        var compilation = await StaticDependencyReuseFixture.AssertCompilesAsync(original);
        var plan = await new StaticDependencyIntroductionService().PrepareAsync(original, fixture.Request);
        plan.Status.ShouldBe(StaticDependencyPlanStatus.Prepared);
        var candidate = plan.Changes.ChangedSolution.ShouldNotBeNull();
        await StaticDependencyReuseFixture.AssertCompilesAsync(candidate);

        var acquired = await StaticDependencyPreparation.AcquireAsync(original, fixture.Request.Selection,
            fixture.Request.ExpectedSourceFingerprint, CancellationToken.None);
        acquired.Blockers.ShouldBeEmpty();
        var receiver = compilation.GetTypeByMetadataName("Fixture.IReader").ShouldNotBeNull();
        var parameters = fixture.Request.Callers.Select(binding =>
            DocumentationCommentId.GetSymbolsForDeclarationId(binding.MethodDocumentationId, compilation)
                .OfType<IMethodSymbol>().ShouldHaveSingleItem().Parameters[binding.ParameterOrdinal]).ToArray();
        var closure = new StaticDependencyIntroductionClosure(acquired.Preparation.ShouldNotBeNull(), fixture.Request, receiver);
        (await closure.AnalyzeAsync(parameters, CancellationToken.None)).ShouldBeEmpty();
        var introduced = await closure.IntroduceAsync(original, CancellationToken.None);
        await StaticDependencyReuseFixture.AssertCompilesAsync(introduced);
        (await closure.VerifyAsync(introduced, CancellationToken.None)).Blockers.ShouldBeEmpty();

        var rootDocument = StaticDependencyReuseFixture.Document(introduced, "Consumer.cs");
        var root = (await rootDocument.GetSyntaxRootAsync()).ShouldNotBeNull();
        var field = root.DescendantNodes().OfType<VariableDeclaratorSyntax>()
            .Single(node => node.Identifier.ValueText == "_reader");
        field.Initializer.ShouldBeNull();
        var initializedRoot = root.ReplaceNode(field, field.WithInitializer(
            SyntaxFactory.EqualsValueClause(SyntaxFactory.ParseExpression("new CountingReader()"))));
        var initialized = introduced.WithDocumentSyntaxRoot(rootDocument.Id, initializedRoot);
        await StaticDependencyReuseFixture.AssertCompilesAsync(initialized);
        var initializerResult = await closure.VerifyAsync(initialized, CancellationToken.None);
        ShouldBlockWith(initializerResult.Blockers, ["introduction.wiring"], "reader field initialization must block even though the constructor overwrites it");
        initializerResult.Changes.ShouldBeEmpty("reader field initialization cannot expose partial changes");

        var entryDocument = StaticDependencyReuseFixture.Document(introduced, "Consumer.Entry.cs");
        var entryRoot = (await entryDocument.GetSyntaxRootAsync()).ShouldNotBeNull();
        var originalCall = entryRoot.DescendantNodes().OfType<InvocationExpressionSyntax>()
            .Single(call => call.Expression.ToString() == "Existing");
        var extraCallRoot = entryRoot.ReplaceNode(originalCall,
            SyntaxFactory.ParseExpression("this._reader.ReadAllText(\"unexpected\")")
                .WithTriviaFrom(originalCall));
        var extraCall = introduced.WithDocumentSyntaxRoot(entryDocument.Id, extraCallRoot);
        await StaticDependencyReuseFixture.AssertCompilesAsync(extraCall);
        var extraCallDocument = StaticDependencyReuseFixture.Document(extraCall, "Consumer.Entry.cs");
        var extraCallModel = (await extraCallDocument.GetSemanticModelAsync()).ShouldNotBeNull();
        var changedRoot = (await extraCallDocument.GetSyntaxRootAsync()).ShouldNotBeNull();
        var changedCall = changedRoot.DescendantNodes().OfType<InvocationExpressionSyntax>()
            .Single(call => call.Expression.ToString() == "this._reader.ReadAllText");
        extraCallModel.GetOperation(changedCall).ShouldBeAssignableTo<IInvocationOperation>()!
            .TargetMethod.GetDocumentationCommentId().ShouldBe(TargetId);

        var extraCallResult = await closure.VerifyAsync(extraCall, CancellationToken.None);
        ShouldBlockWith(extraCallResult.Blockers, ["introduction.reader-use"], "reader calls at unselected sites must block even when the target method matches");
        extraCallResult.Changes.ShouldBeEmpty("reader calls at unselected sites cannot expose partial changes");
        await fixture.AssertUntouchedAsync();
    }

    [Fact]
    public async Task rejects_nonrequired_or_byref_appended_reader_parameters()
    {
        foreach (var (caseName, declaration) in new[]
        {
            ("optional", "IReader reader = null!"),
            ("in", "in IReader reader"),
            ("ref", "ref IReader reader"),
            ("out", "out IReader reader")
        })
        {
            using var fixture = await CreateAsync();
            var original = fixture.Solution;
            var compilation = await StaticDependencyReuseFixture.AssertCompilesAsync(original);
            var acquired = await StaticDependencyPreparation.AcquireAsync(original, fixture.Request.Selection,
                fixture.Request.ExpectedSourceFingerprint, CancellationToken.None);
            acquired.Blockers.ShouldBeEmpty();
            var receiver = compilation.GetTypeByMetadataName("Fixture.IReader").ShouldNotBeNull();
            var parameters = fixture.Request.Callers.Select(binding =>
                DocumentationCommentId.GetSymbolsForDeclarationId(binding.MethodDocumentationId, compilation)
                    .OfType<IMethodSymbol>().ShouldHaveSingleItem().Parameters[binding.ParameterOrdinal]).ToArray();
            var closure = new StaticDependencyIntroductionClosure(acquired.Preparation.ShouldNotBeNull(), fixture.Request, receiver);
            (await closure.AnalyzeAsync(parameters, CancellationToken.None)).ShouldBeEmpty();
            var introduced = await closure.IntroduceAsync(original, CancellationToken.None);
            await StaticDependencyReuseFixture.AssertCompilesAsync(introduced);
            (await closure.VerifyAsync(introduced, CancellationToken.None)).Blockers.ShouldBeEmpty();

            var document = StaticDependencyReuseFixture.Document(introduced, "Consumer.Forward.cs");
            var root = (await document.GetSyntaxRootAsync()).ShouldNotBeNull();
            var constructor = root.DescendantNodes().OfType<ConstructorDeclarationSyntax>()
                .Single(node => node.ParameterList.Parameters[0].Type!.ToString() == "bool");
            var appended = constructor.ParameterList.Parameters.Last();
            var replacement = SyntaxFactory.ParseParameterList("(" + declaration + ")").Parameters.Single()
                .WithTriviaFrom(appended);
            var changedConstructor = constructor.WithParameterList(
                constructor.ParameterList.WithParameters(constructor.ParameterList.Parameters.Replace(appended, replacement)));
            if (caseName == "out")
            {
                var initializer = changedConstructor.Initializer.ShouldNotBeNull();
                var forwarded = initializer.ArgumentList.Arguments.Last();
                changedConstructor = changedConstructor.WithInitializer(initializer.WithArgumentList(
                    initializer.ArgumentList.WithArguments(initializer.ArgumentList.Arguments.Replace(forwarded,
                        forwarded.WithExpression(SyntaxFactory.ParseExpression("reader = null!"))))));
            }

            var corrupted = introduced.WithDocumentSyntaxRoot(document.Id, root.ReplaceNode(constructor, changedConstructor));
            await StaticDependencyReuseFixture.AssertCompilesAsync(corrupted);
            var changedDocument = StaticDependencyReuseFixture.Document(corrupted, "Consumer.Forward.cs");
            var changedRoot = (await changedDocument.GetSyntaxRootAsync()).ShouldNotBeNull();
            var changedModel = (await changedDocument.GetSemanticModelAsync()).ShouldNotBeNull();
            var changed = changedRoot.DescendantNodes().OfType<ConstructorDeclarationSyntax>()
                .Single(node => node.ParameterList.Parameters[0].Type!.ToString() == "bool");
            var reader = changedModel.GetDeclaredSymbol(changed).ShouldNotBeNull().Parameters.Last();
            reader.IsOptional.ShouldBe(caseName == "optional");
            reader.RefKind.ShouldBe(caseName switch
            {
                "in" => RefKind.In,
                "ref" => RefKind.Ref,
                "out" => RefKind.Out,
                _ => RefKind.None
            });

            var result = await closure.VerifyAsync(corrupted, CancellationToken.None);

            ShouldBlockWith(result.Blockers, ["introduction.wiring"],
                "the appended reader parameter shape itself must block " + caseName);
            result.Changes.ShouldBeEmpty("a rejected candidate must not expose partial constructor edits");
            await fixture.AssertUntouchedAsync();
        }
    }

    private static Dictionary<string, string> AliasedSources(string leftType, string? rightType = null,
        bool unsafeDeclarations = false)
    {
        var sources = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["Contracts.cs"] = StaticDependencyReuseFixture.Contracts,
            ["Consumer.cs"] = Root,
            ["Consumer.Forward.cs"] = Forward,
            ["Consumer.Entry.cs"] = Entry,
            ["Callers.cs"] = Callers
        };
        var second = rightType is null ? string.Empty
            : $"    internal Consumer({rightType} token) : this(\"alias\") {{ }}\n";
        var firstArgument = rightType switch
        {
            null => "\"alias\"",
            "Right::Shared.Token" => "new Right::Shared.Token()",
            "Right::Shared.Token[]" => "new Right::Shared.Token[0]",
            _ => $"new {rightType}()"
        };
        var classDeclaration = unsafeDeclarations ? "internal unsafe sealed partial class Consumer" :
            "internal sealed partial class Consumer";
        sources["Consumer.Alias.cs"] =
            $"extern alias Left;\nextern alias Right;\nnamespace Fixture;\n{classDeclaration}\n{{\n" +
            $"    internal Consumer({leftType} token) : this({firstArgument}) {{ }}\n{second}}}\n";
        return sources;
    }

    private const string CallerArgumentBag = """
        internal sealed class ExprBag : System.Collections.IEnumerable
        {
            internal string Expr = "";
            public void Add(string item,
                [System.Runtime.CompilerServices.CallerArgumentExpression("item")] string expr = "") => Expr = expr;
            public System.Collections.IEnumerator GetEnumerator() => System.Array.Empty<int>().GetEnumerator();
        }
        """;

    private const string CollectionProbe = """
        internal sealed partial class Consumer
        {
            internal static int Probe()
            {
                LineBag bag = [1];
                return bag.Line;
            }
        }
        """;

    private const string TextExtensions = """
        namespace Fixture;
        internal static class TextExtensions
        {
            internal static int Size(this string text) => text.Length;
            internal static int Lined(this string text,
                [System.Runtime.CompilerServices.CallerLineNumber] int line = 0) => text.Length + line;
        }
        """;

    private static string WithEntryMember(string member) => Entry.Replace(
        "    internal string Read(string path)", member + "\n    internal string Read(string path)",
        StringComparison.Ordinal);

    [Fact]
    public async Task blocks_collection_expressions_whose_hidden_calls_take_caller_information()
    {
        const string lineAdd = """
            internal sealed class LineBag : System.Collections.IEnumerable
            {
                internal int Line;
                public void Add(int item, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0) => Line = line;
                public System.Collections.IEnumerator GetEnumerator() => System.Array.Empty<int>().GetEnumerator();
            }
            """;
        const string lineConstructor = """
            internal sealed class LineBag : System.Collections.IEnumerable
            {
                internal int Line;
                public LineBag([System.Runtime.CompilerServices.CallerLineNumber] int line = 0) => Line = line;
                public void Add(int item) { }
                public System.Collections.IEnumerator GetEnumerator() => System.Array.Empty<int>().GetEnumerator();
            }
            """;
        const string plainAdd = """
            internal sealed class LineBag : System.Collections.IEnumerable
            {
                internal int Line;
                public void Add(int item, int line = 0) => Line = line;
                public System.Collections.IEnumerator GetEnumerator() => System.Array.Empty<int>().GetEnumerator();
            }
            """;
        const string extensionAdd = """
            internal sealed class LineBag : System.Collections.IEnumerable
            {
                internal int Line;
                public System.Collections.IEnumerator GetEnumerator() => System.Array.Empty<int>().GetEnumerator();
            }
            internal static class LineBagExtensions
            {
                public static void Add(this LineBag bag, int item,
                    [System.Runtime.CompilerServices.CallerLineNumber] int line = 0) => bag.Line = line;
            }
            """;
        const string lineBuilder = """
            [System.Runtime.CompilerServices.CollectionBuilder(typeof(LineBagBuilder), "Create")]
            internal sealed class LineBag : System.Collections.Generic.IEnumerable<int>
            {
                internal int Line;
                public System.Collections.Generic.IEnumerator<int> GetEnumerator() => null!;
                System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => null!;
            }
            internal static class LineBagBuilder
            {
                internal static LineBag Create([System.Runtime.CompilerServices.CallerLineNumber] int line = 0,
                    System.ReadOnlySpan<int> items = default) => new() { Line = line };
            }
            """;
        // The builder replaces Add, so the caller-information Add is never called.
        const string builderWithLineAdd = """
            [System.Runtime.CompilerServices.CollectionBuilder(typeof(LineBagBuilder), "Create")]
            internal sealed class LineBag : System.Collections.Generic.IEnumerable<int>
            {
                internal int Line;
                public void Add(int item, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0) => Line = line;
                public System.Collections.Generic.IEnumerator<int> GetEnumerator() => null!;
                System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => null!;
            }
            internal static class LineBagBuilder
            {
                internal static LineBag Create(System.ReadOnlySpan<int> items) => new();
            }
            """;
        // The compiler builds span and interface targets itself and never calls these extensions.
        const string spanProbe = """
            internal sealed partial class Consumer
            {
                internal static int Probe()
                {
                    System.Span<int> span = [1];
                    return span.Length;
                }
            }
            internal static class SpanExtensions
            {
                public static void Add(this System.Span<int> span, int item,
                    [System.Runtime.CompilerServices.CallerLineNumber] int line = 0) { }
            }
            """;
        const string interfaceProbe = """
            internal sealed partial class Consumer
            {
                internal static int Probe()
                {
                    System.Collections.Generic.IList<int> list = [1];
                    return list.Count;
                }
            }
            internal static class ListExtensions
            {
                public static void Add(this System.Collections.Generic.IList<int> list, int item,
                    [System.Runtime.CompilerServices.CallerLineNumber] int line = 0) { }
            }
            """;
        const string untouchedDocument = """
            namespace Fixture;
            internal sealed class LineBag : System.Collections.IEnumerable
            {
                internal int Line;
                public void Add(int item, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0) => Line = line;
                public System.Collections.IEnumerator GetEnumerator() => System.Array.Empty<int>().GetEnumerator();
            }
            internal static class Other
            {
                internal static int Probe()
                {
                    LineBag bag = [1];
                    return bag.Line;
                }
            }
            """;
        const string entryProbe = "    internal static int Probe()\n    {\n        LineBag bag = [1];\n        return bag.Line;\n    }";
        // Blocker is null where the plan must be Prepared. Roslyn exposes the default arguments of
        // a collection's constructor or builder, so the default comparison judges them; Add calls
        // are hidden, so only changed documents with caller-information Add candidates refuse.
        var cases = new (string Name, string File, string Source, string? Blocker)[]
        {
            ("CallerLineNumber extension Add below the inserted root field", "Consumer.cs",
                Root + "\n" + CollectionProbe + "\n" + extensionAdd, "compiler-collection"),
            ("CallerLineNumber builder below the inserted root field", "Consumer.cs",
                Root + "\n" + CollectionProbe + "\n" + lineBuilder, "compiler-defaults"),
            ("CallerLineNumber builder whose line does not move", "Consumer.Entry.cs",
                WithEntryMember(entryProbe) + "\n" + lineBuilder, null),
            ("builder that replaces a CallerLineNumber Add below the inserted root field", "Consumer.cs",
                Root + "\n" + CollectionProbe + "\n" + builderWithLineAdd, null),
            ("span target beside a CallerLineNumber span Add extension", "Consumer.cs",
                Root + "\n" + spanProbe, null),
            ("interface target beside a CallerLineNumber interface Add extension", "Consumer.cs",
                Root + "\n" + interfaceProbe, null),
            ("CallerLineNumber Add in a document the introduction does not change", "Other.cs",
                untouchedDocument, null),
            ("selected element passed to a CallerArgumentExpression Add", "Consumer.Entry.cs",
                WithEntryMember("    internal string Expr(string path)\n    {\n" +
                    "        ExprBag bag = [System.IO.File.ReadAllText(path)];\n        return bag.Expr;\n    }") +
                "\n" + CallerArgumentBag, "compiler-collection"),
            ("CallerLineNumber Add below the inserted root field", "Consumer.cs",
                Root + "\n" + CollectionProbe + "\n" + lineAdd, "compiler-collection"),
            ("CallerLineNumber Add whose line does not move, refused conservatively", "Consumer.Entry.cs",
                WithEntryMember(entryProbe) + "\n" + lineAdd, "compiler-collection"),
            ("CallerLineNumber collection constructor below the inserted root field", "Consumer.cs",
                Root + "\n" + CollectionProbe + "\n" + lineConstructor, "compiler-defaults"),
            ("CallerLineNumber collection constructor whose line does not move", "Consumer.Entry.cs",
                WithEntryMember(entryProbe) + "\n" + lineConstructor, null),
            ("Add without caller information below the inserted root field", "Consumer.cs",
                Root + "\n" + CollectionProbe + "\n" + plainAdd, null),
            ("selected element in an array collection expression", "Consumer.Entry.cs",
                WithEntryMember("    internal string Values(string path)\n    {\n" +
                    "        string[] values = [System.IO.File.ReadAllText(path)];\n        return values[0];\n    }"),
                null)
        };

        foreach (var (name, file, source, blocker) in cases)
        {
            source.ShouldNotBe(file == "Consumer.cs" ? Root : Entry, name);
            using var fixture = await CreateAsync(overrides: new Dictionary<string, string>(StringComparer.Ordinal)
            {
                [file] = source
            });
            var original = fixture.Solution;
            await StaticDependencyReuseFixture.AssertCompilesAsync(original);
            var document = StaticDependencyReuseFixture.Document(original, file);
            var collection = (await document.GetSyntaxRootAsync()).ShouldNotBeNull().DescendantNodes()
                .OfType<CollectionExpressionSyntax>().ShouldHaveSingleItem(name);
            var model = (await document.GetSemanticModelAsync()).ShouldNotBeNull();
            model.GetOperation(collection).ShouldNotBeNull(name).DescendantsAndSelf()
                .OfType<ICollectionExpressionOperation>().ShouldHaveSingleItem(name);

            var plan = await new StaticDependencyIntroductionService().PrepareAsync(original, fixture.Request);

            if (blocker is not null)
            {
                plan.Status.ShouldBe(StaticDependencyPlanStatus.Blocked, name);
                plan.Sites.ShouldContain(site => site.Code ==
                    $"introduction.{blocker}:{document.FilePath}:{collection.SpanStart}", name);
                ShouldBlockWith(plan.Sites, ["introduction." + blocker], "collection expression: " + name);
                plan.Documents.ShouldBeEmpty(name);
                plan.Closure.ShouldBeEmpty(name);
                plan.Changes.HasChanges.ShouldBeFalse(name);
            }
            else
            {
                plan.Status.ShouldBe(StaticDependencyPlanStatus.Prepared, name);
                await StaticDependencyReuseFixture.AssertCompilesAsync(plan.Changes.ChangedSolution.ShouldNotBeNull());
            }
        }
    }

    [Fact]
    public async Task blocks_hidden_collections_whose_add_takes_caller_information()
    {
        const string lineBag = """
            internal class LineBag : System.Collections.Generic.IEnumerable<int>
            {
                internal int Line;
                public void Add(int item, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0) => Line = line;
                public System.Collections.Generic.IEnumerator<int> GetEnumerator() =>
                    ((System.Collections.Generic.IEnumerable<int>)System.Array.Empty<int>()).GetEnumerator();
                System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
            }
            """;
        const string constructorLineBag = """
            internal sealed class LineBag : System.Collections.Generic.IEnumerable<int>
            {
                internal int Line;
                public LineBag([System.Runtime.CompilerServices.CallerLineNumber] int line = 0) => Line = line;
                public void Add(int item) { }
                public System.Collections.Generic.IEnumerator<int> GetEnumerator() =>
                    ((System.Collections.Generic.IEnumerable<int>)System.Array.Empty<int>()).GetEnumerator();
                System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
            }
            """;
        const string lineInterface = """
            internal interface ILineBag : System.Collections.Generic.IEnumerable<int>
            {
                void Add(int item, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0);
            }
            internal sealed class LineBag : ILineBag
            {
                internal int Line;
                public void Add(int item, int line = 0) => Line = line;
                public System.Collections.Generic.IEnumerator<int> GetEnumerator() =>
                    ((System.Collections.Generic.IEnumerable<int>)System.Array.Empty<int>()).GetEnumerator();
                System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
            }
            """;
        const string exprBag = """
            internal sealed class ExprBag : System.Collections.Generic.IEnumerable<string>
            {
                internal string Expr = "";
                public void Add(string item,
                    [System.Runtime.CompilerServices.CallerArgumentExpression("item")] string expr = "") => Expr = expr;
                public System.Collections.Generic.IEnumerator<string> GetEnumerator() =>
                    ((System.Collections.Generic.IEnumerable<string>)System.Array.Empty<string>()).GetEnumerator();
                System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
            }
            """;
        const string paramsProbe = """
            internal static class Probe
            {
                private static int Use(params LineBag bag) => bag.Line;
                internal static int Run() => Use(1);
            }
            """;
        const string typeParameterProbe = """
            internal static class Probe
            {
                private static T Make<T>() where T : LineBag, new() => [1];
                internal static int Run() => Make<LineBag>().Line;
            }
            """;
        const string interfaceConstraintProbe = """
            internal static class Probe
            {
                private static T Make<T>() where T : ILineBag, new() => [1];
                internal static int Run() => Make<LineBag>().Line;
            }
            """;
        var forwardWithParams = Forward
            .Replace("var forwarded = System.IO.File.ReadAllText(path);",
                "var forwarded = Use(System.IO.File.ReadAllText(path));", StringComparison.Ordinal)
            .Replace("    internal Consumer(bool flag)",
                "    private static string Use(params ExprBag bag) => bag.Expr;\n    internal Consumer(bool flag)",
                StringComparison.Ordinal) + "\n" + exprBag;
        forwardWithParams.ShouldContain("Use(System.IO.File.ReadAllText(path))");
        forwardWithParams.ShouldContain("params ExprBag");
        // A params collection is an implicit collection expression without collection syntax, and
        // a type-parameter target reaches Add through its constraints: neither exposes the Add call.
        var cases = new (string Name, string File, string Source, LanguageVersion Version, string Anchor, string Kind)[]
        {
            ("params collection whose Add takes CallerLineNumber, below the inserted root field", "Consumer.cs",
                Root + "\n" + paramsProbe + "\n" + lineBag, LanguageVersion.CSharp13, "Use(1)",
                "compiler-collection"),
            ("params collection whose Add takes the selected call's expression in a forwarding body",
                "Consumer.Forward.cs", forwardWithParams, LanguageVersion.CSharp13,
                "Use(System.IO.File.ReadAllText(path))", "compiler-collection"),
            ("type-parameter target whose class constraint's Add takes CallerLineNumber", "Consumer.cs",
                Root + "\n" + typeParameterProbe + "\n" + lineBag, LanguageVersion.CSharp12, "[1]",
                "compiler-collection"),
            ("type-parameter target whose interface constraint's Add takes CallerLineNumber", "Consumer.cs",
                Root + "\n" + interfaceConstraintProbe + "\n" + lineInterface, LanguageVersion.CSharp12, "[1]",
                "compiler-collection"),
            ("params collection whose constructor takes CallerLineNumber, below the inserted root field",
                "Consumer.cs", Root + "\n" + paramsProbe + "\n" + constructorLineBag, LanguageVersion.CSharp13,
                "Use(1)", "compiler-defaults")
        };

        foreach (var (name, file, source, version, anchor, kind) in cases)
        {
            using var fixture = await CreateAsync(overrides: new Dictionary<string, string>(StringComparer.Ordinal)
            {
                [file] = source
            }, languageVersion: version);
            var original = fixture.Solution;
            await StaticDependencyReuseFixture.AssertCompilesAsync(original);
            var document = StaticDependencyReuseFixture.Document(original, file);
            var text = (await document.GetTextAsync()).ToString();
            var anchorStart = text.IndexOf(anchor, StringComparison.Ordinal);
            anchorStart.ShouldBeGreaterThanOrEqualTo(0, name);
            text.IndexOf(anchor, anchorStart + 1, StringComparison.Ordinal).ShouldBe(-1, name);

            var plan = await new StaticDependencyIntroductionService().PrepareAsync(original, fixture.Request);

            plan.Status.ShouldBe(StaticDependencyPlanStatus.Blocked, name);
            ShouldBlockWith(plan.Sites, ["introduction." + kind], "hidden collection: " + name);
            var prefix = $"introduction.{kind}:{document.FilePath}:";
            var offset = int.Parse(plan.Sites.Single(site => site.Code.StartsWith(prefix, StringComparison.Ordinal))
                .Code[prefix.Length..], System.Globalization.CultureInfo.InvariantCulture);
            offset.ShouldBeInRange(anchorStart, anchorStart + anchor.Length - 1, name);
            plan.Documents.ShouldBeEmpty(name);
            plan.Closure.ShouldBeEmpty(name);
            plan.Changes.HasChanges.ShouldBeFalse(name);
            await fixture.AssertUntouchedAsync();
        }
    }

    [Fact]
    public async Task refuses_runtime_activation_and_authored_interceptors()
    {
        var separator = Path.DirectorySeparatorChar;
        // Line 14, character 38 is the Log name in Run(). The (path, line, character) form names a
        // source position, so inserting lines into the target document would retarget it.
        var interceptors = """
            namespace System.Runtime.CompilerServices
            {
                [System.AttributeUsage(System.AttributeTargets.Method, AllowMultiple = true)]
                internal sealed class InterceptsLocationAttribute : System.Attribute
                {
                    public InterceptsLocationAttribute(string filePath, int line, int character) { }
                }
            }
            namespace Fixture
            {
                internal static class Interception
                {
                    internal static int Log(int value) => value;
                    internal static int Run() => Log(1);
                    [System.Runtime.CompilerServices.InterceptsLocation(@"%ROOT%SEPInterceptors.cs", 14, 38)]
                    internal static int Intercepted(int value) => value * 100;
                }
            }
            """.Replace("SEP", separator.ToString(), StringComparison.Ordinal);
        var cases = new (string Name, string File, string Source, string Anchor, bool Features)[]
        {
            ("assembly scanning through a reflection property", "Scanner.cs", """
                namespace Fixture;
                internal static class Scanner
                {
                    internal static int Count() => System.Linq.Enumerable.Count(typeof(Scanner).Assembly.DefinedTypes);
                }
                """, "DefinedTypes", false),
            ("activation through Expression.New", "Scanner.cs", """
                namespace Fixture;
                internal static class Scanner
                {
                    internal static object Create(System.Type type) =>
                        System.Linq.Expressions.Expression.Lambda<System.Func<object>>(
                            System.Linq.Expressions.Expression.New(type)).Compile()();
                }
                """, "New(type)", false),
            ("authored line-based interceptor", "Interceptors.cs", interceptors,
                "System.Runtime.CompilerServices.InterceptsLocation(", true)
        };

        foreach (var (name, file, source, anchor, features) in cases)
        {
            using var fixture = await CreateAsync(overrides: new Dictionary<string, string>(StringComparer.Ordinal)
            {
                [file] = source
            }, dynamicBinder: true, features: features ? [new("InterceptorsNamespaces", "Fixture")] : null);
            var original = fixture.Solution;
            await StaticDependencyReuseFixture.AssertCompilesAsync(original);
            var document = StaticDependencyReuseFixture.Document(original, file);
            var text = (await document.GetTextAsync()).ToString();
            var anchorStart = text.IndexOf(anchor, StringComparison.Ordinal);
            anchorStart.ShouldBeGreaterThanOrEqualTo(0, name);

            var plan = await new StaticDependencyIntroductionService().PrepareAsync(original, fixture.Request);

            plan.Status.ShouldBe(StaticDependencyPlanStatus.Blocked, name);
            var kind = features ? "introduction.interceptor" : "introduction.reflection";
            ShouldBlockWith(plan.Sites, [kind], name);
            plan.Sites.ShouldContain(site => site.Code == $"{kind}:{document.FilePath}:{anchorStart}", name);
            plan.Documents.ShouldBeEmpty(name);
            plan.Changes.HasChanges.ShouldBeFalse(name);
            await fixture.AssertUntouchedAsync();
        }
    }

    [Fact]
    public async Task refuses_candidates_whose_published_text_does_not_parse_back()
    {
        // Each list ends in a directive. The appended parameter or argument lands before that
        // directive trivia, so the published text would put the directive mid-line. Conditional
        // directives are refused earlier, so these lists end in a pragma.
        var cases = new[]
        {
            (Name: "root constructor parameter list", File: "Consumer.cs", Default: Root,
                Source: Root.Replace("internal Consumer(int code, string path)",
                    "internal Consumer(int code, string path\n#pragma warning disable CS0168\n        )",
                    StringComparison.Ordinal)),
            (Name: "forwarding initializer argument list", File: "Consumer.Forward.cs", Default: Forward,
                Source: Forward.Replace(": this(7, path)", ": this(7, path\n#pragma warning disable CS0168\n        )",
                    StringComparison.Ordinal)),
            (Name: "caller creation argument list", File: "Callers.cs", Default: Callers,
                Source: Callers.Replace("new Consumer(code, path: path);",
                    "new Consumer(code, path: path\n#pragma warning disable CS0168\n            );", StringComparison.Ordinal))
        };
        foreach (var (name, file, defaultSource, source) in cases)
        {
            source.ShouldNotBe(defaultSource, name);
            using var fixture = await CreateAsync(overrides: new Dictionary<string, string>(StringComparer.Ordinal)
            {
                [file] = source
            });
            var original = fixture.Solution;
            var document = StaticDependencyReuseFixture.Document(original, file);

            var plan = await new StaticDependencyIntroductionService().PrepareAsync(original, fixture.Request);

            plan.Status.ShouldBe(StaticDependencyPlanStatus.Blocked, name);
            ShouldBlockWith(plan.Sites, ["introduction.rendering"], name);
            plan.Sites.ShouldContain(site => site.Code == $"introduction.rendering:{document.FilePath}:0", name);
            plan.Documents.ShouldBeEmpty(name);
            plan.Changes.HasChanges.ShouldBeFalse(name);
            await fixture.AssertUntouchedAsync();
        }
    }

    [Fact]
    public async Task refuses_static_constructors_with_an_accurate_reason()
    {
        var cases = new[]
        {
            (Name: "explicit static constructor", Member: "    static Consumer() { }"),
            (Name: "static field initializer", Member: "    private static readonly string Prefix = \"p\";")
        };
        foreach (var (name, member) in cases)
        {
            var root = Root.Replace("    private readonly int _code;", member + "\n    private readonly int _code;",
                StringComparison.Ordinal);
            root.ShouldNotBe(Root, name);
            using var fixture = await CreateAsync(overrides: new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["Consumer.cs"] = root
            });

            var plan = await new StaticDependencyIntroductionService().PrepareAsync(fixture.Solution, fixture.Request);

            plan.Status.ShouldBe(StaticDependencyPlanStatus.Blocked, name);
            ShouldBlockWith(plan.Sites, ["introduction.constructors"], name);
            plan.Sites.ShouldContain(site => site.Code.StartsWith("introduction.constructors", StringComparison.Ordinal)
                && site.Message.Contains("static constructor", StringComparison.OrdinalIgnoreCase)
                && site.Message.Contains("static field initializer", StringComparison.OrdinalIgnoreCase), name);
            await fixture.AssertUntouchedAsync();
        }
    }

    [Fact]
    public async Task prepares_selected_calls_used_as_extension_receivers_in_constructor_bodies()
    {
        const string forwardCall = "var forwarded = System.IO.File.ReadAllText(path);";
        const string rootCall = "_initial = FileAlias.ReadAllText(path: path + \"-root\");";
        var cases = new (string Name, string File, string Source, string CandidateConstructor, string Expected,
            bool MustBlock)[]
        {
            ("forwarding body", "Consumer.Forward.cs",
                Forward.Replace(forwardCall, "var forwarded = System.IO.File.ReadAllText(path).Size();",
                    StringComparison.Ordinal),
                "M:Fixture.Consumer.#ctor(System.String,Fixture.IReader)", "this._reader.ReadAllText(path).Size()", false),
            ("root body", "Consumer.cs",
                Root.Replace(rootCall, "_initial = FileAlias.ReadAllText(path: path + \"-root\").Size().ToString();",
                    StringComparison.Ordinal),
                "M:Fixture.Consumer.#ctor(System.Int32,System.String,Fixture.IReader)",
                "this._reader.ReadAllText(path: path + \"-root\").Size()", false),
            ("root body with a CallerLineNumber extension whose line moves", "Consumer.cs",
                Root.Replace(rootCall, "_initial = FileAlias.ReadAllText(path: path + \"-root\").Lined().ToString();",
                    StringComparison.Ordinal),
                "", "", true)
        };

        foreach (var (name, file, source, candidateConstructor, expected, mustBlock) in cases)
        {
            source.ShouldNotBe(file == "Consumer.cs" ? Root : Forward, name);
            using var fixture = await CreateAsync(overrides: new Dictionary<string, string>(StringComparer.Ordinal)
            {
                [file] = source,
                ["Extensions.cs"] = TextExtensions
            });
            var original = fixture.Solution;
            await StaticDependencyReuseFixture.AssertCompilesAsync(original);
            var document = StaticDependencyReuseFixture.Document(original, file);
            var model = (await document.GetSemanticModelAsync()).ShouldNotBeNull();
            var selected = (await document.GetSyntaxRootAsync()).ShouldNotBeNull().DescendantNodes()
                .OfType<InvocationExpressionSyntax>()
                .Single(call => model.GetOperation(call) is IInvocationOperation operation
                    && operation.TargetMethod.GetDocumentationCommentId() == SourceId);
            var extensionCall = model.GetOperation(selected.Parent!.Parent!).ShouldBeAssignableTo<IInvocationOperation>()!;
            extensionCall.TargetMethod.IsExtensionMethod.ShouldBeTrue(name);
            var receiver = extensionCall.Arguments[0];
            receiver.IsImplicit.ShouldBeTrue("the reduced extension receiver is an implicit argument in " + name);
            receiver.ArgumentKind.ShouldBe(ArgumentKind.Explicit, name);

            var plan = await new StaticDependencyIntroductionService().PrepareAsync(original, fixture.Request);

            if (mustBlock)
            {
                plan.Status.ShouldBe(StaticDependencyPlanStatus.Blocked, name);
                ShouldBlockWith(plan.Sites, ["introduction.compiler-arguments", "introduction.compiler-defaults"],
                    "a moved CallerLineNumber default must still block in " + name);
                plan.Documents.ShouldBeEmpty(name);
                plan.Changes.HasChanges.ShouldBeFalse(name);
                continue;
            }

            plan.Status.ShouldBe(StaticDependencyPlanStatus.Prepared, name);
            var candidate = plan.Changes.ChangedSolution.ShouldNotBeNull();
            await StaticDependencyReuseFixture.AssertCompilesAsync(candidate);
            var after = await ConstructorAsync(candidate, file, candidateConstructor);
            var mapped = after.Syntax.Body.ShouldNotBeNull().DescendantNodes().OfType<InvocationExpressionSyntax>()
                .Single(call => call.ToString() == expected);
            var rewritten = after.Model.GetOperation(mapped).ShouldBeAssignableTo<IInvocationOperation>()!;
            rewritten.TargetMethod.GetDocumentationCommentId().ShouldBe("M:Fixture.TextExtensions.Size(System.String)", name);
            rewritten.Arguments[0].Value.ShouldBeAssignableTo<IInvocationOperation>()!
                .TargetMethod.GetDocumentationCommentId().ShouldBe(TargetId, name);
        }
    }

    [Fact]
    public async Task prepares_selected_calls_inside_params_collections_in_constructor_bodies()
    {
        var forward = Forward.Replace("var forwarded = System.IO.File.ReadAllText(path);",
            "var forwarded = string.Concat(System.IO.File.ReadAllText(path), \"a\", \"b\", \"c\", \"d\");",
            StringComparison.Ordinal);
        forward.ShouldNotBe(Forward);
        using var fixture = await CreateAsync(overrides: new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["Consumer.Forward.cs"] = forward
        }, languageVersion: LanguageVersion.CSharp13);
        var original = fixture.Solution;
        var before = await ConstructorAsync(original, "Consumer.Forward.cs", ForwardId);
        var concat = before.Syntax.Body.ShouldNotBeNull().DescendantNodes().OfType<InvocationExpressionSyntax>()
            .Single(call => call.Expression.ToString() == "string.Concat");
        var concatCall = before.Model.GetOperation(concat).ShouldBeAssignableTo<IInvocationOperation>()!;
        var collection = concatCall.Arguments.ShouldHaveSingleItem();
        collection.ArgumentKind.ShouldBe(ArgumentKind.ParamCollection);
        collection.IsImplicit.ShouldBeTrue();

        var plan = await new StaticDependencyIntroductionService().PrepareAsync(original, fixture.Request);

        plan.Status.ShouldBe(StaticDependencyPlanStatus.Prepared,
            "a selected call inside a C# 13 params collection is user-written syntax, not a compiler-supplied value");
        var candidate = plan.Changes.ChangedSolution.ShouldNotBeNull();
        await StaticDependencyReuseFixture.AssertCompilesAsync(candidate);
        var after = await ConstructorAsync(candidate, "Consumer.Forward.cs",
            "M:Fixture.Consumer.#ctor(System.String,Fixture.IReader)");
        var candidateConcat = after.Syntax.Body.ShouldNotBeNull().DescendantNodes().OfType<InvocationExpressionSyntax>()
            .Single(call => call.Expression.ToString() == "string.Concat");
        var candidateCall = after.Model.GetOperation(candidateConcat).ShouldBeAssignableTo<IInvocationOperation>()!;
        candidateCall.TargetMethod.GetDocumentationCommentId().ShouldBe(concatCall.TargetMethod.GetDocumentationCommentId());
        candidateCall.Arguments.ShouldHaveSingleItem().ArgumentKind.ShouldBe(ArgumentKind.ParamCollection);
        var mapped = candidateConcat.DescendantNodes().OfType<InvocationExpressionSyntax>()
            .Single(call => call.ToString() == "this._reader.ReadAllText(path)");
        after.Model.GetOperation(mapped).ShouldBeAssignableTo<IInvocationOperation>()!
            .TargetMethod.GetDocumentationCommentId().ShouldBe(TargetId);
    }

    [Fact]
    public async Task gives_each_compiler_value_blocker_its_own_identifier_at_the_changed_site()
    {
        const string probe = """
            internal sealed partial class Consumer
            {
                internal static int Probe()
                {
                    using var resource = new LineResource();
                    return Stamp();
                }
                private static int Stamp([System.Runtime.CompilerServices.CallerLineNumber] int line = 0) => line;
            }
            internal ref struct LineResource
            {
                public void Dispose([System.Runtime.CompilerServices.CallerLineNumber] int line = 0) { }
            }
            """;
        using var fixture = await CreateAsync(overrides: new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["Consumer.cs"] = Root + "\n" + probe
        });
        var original = fixture.Solution;
        var document = StaticDependencyReuseFixture.Document(original, "Consumer.cs");
        var root = (await document.GetSyntaxRootAsync()).ShouldNotBeNull();
        var stamp = root.DescendantNodes().OfType<InvocationExpressionSyntax>()
            .Single(call => call.Expression.ToString() == "Stamp");
        var probeMethod = root.DescendantNodes().OfType<MethodDeclarationSyntax>()
            .Single(method => method.Identifier.ValueText == "Probe");

        var plan = await new StaticDependencyIntroductionService().PrepareAsync(original, fixture.Request);

        plan.Status.ShouldBe(StaticDependencyPlanStatus.Blocked);
        plan.Sites.Select(site => site.Id).ShouldBeUnique();
        plan.Sites.ShouldContain(site => site.Code ==
            $"introduction.compiler-defaults:{document.FilePath}:{stamp.SpanStart}");
        var generated = plan.Sites.Where(site =>
            site.Code.StartsWith("introduction.compiler-invocations:", StringComparison.Ordinal)).ShouldHaveSingleItem();
        var offset = int.Parse(generated.Code[(generated.Code.LastIndexOf(':') + 1)..],
            System.Globalization.CultureInfo.InvariantCulture);
        probeMethod.Span.Contains(offset).ShouldBeTrue(
            "the compiler-generated Dispose blocker must point into the method whose disposal moved");
    }

    // Blocker kinds name why a plan or verification refused, without paths or offsets. An
    // atomic refusal only repeats another blocker on each selected site, so it is left out.
    internal static string[] BlockerKinds(IEnumerable<StaticDependencySite> sites) => sites
        .Where(site => site.Disposition == StaticDependencySiteDisposition.Blocked
            && site.Code != "introduction.atomic-refusal")
        .Select(site => site.Code.Split(':')[0])
        .Distinct(StringComparer.Ordinal)
        .Order(StringComparer.Ordinal)
        .ToArray();

    [Fact]
    public async Task prepares_compiler_supplied_values_that_the_introduction_does_not_move()
    {
        const string helpers =
            "    private static string Member([System.Runtime.CompilerServices.CallerMemberName] string member = \"\") => member;\n" +
            "    private static string Expr(int value,\n" +
            "        [System.Runtime.CompilerServices.CallerArgumentExpression(\"value\")] string expr = \"\") => expr;\n" +
            "    private static string AtLine(";
        var forward = "namespace Fixture;\n" + CallerLineForward
            .Replace("_ = forwarded;", "_ = AtLine(path) + Member() + Expr(path.Length);", StringComparison.Ordinal)
            .Replace("    private static string AtLine(", helpers, StringComparison.Ordinal);
        var callers = Callers.Replace("    internal static string Third(IReader supplied)",
            "    internal static int Stamped()\n    {\n        using var resource = new LineResource();\n" +
            "        return Stamp();\n    }\n" +
            "    private static int Stamp([System.Runtime.CompilerServices.CallerLineNumber] int line = 0) => line;\n" +
            "    internal static string Third(IReader supplied)", StringComparison.Ordinal) +
            "\ninternal ref struct LineResource\n{\n" +
            "    public void Dispose([System.Runtime.CompilerServices.CallerLineNumber] int line = 0) { }\n}\n";
        forward.ShouldContain("Member() + Expr(path.Length)");
        forward.ShouldContain("CallerArgumentExpression");
        callers.ShouldContain("Stamped()");
        using var fixture = await CreateAsync(overrides: new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["Consumer.Forward.cs"] = forward,
            ["Callers.cs"] = callers
        });
        var original = fixture.Solution;
        await StaticDependencyReuseFixture.AssertCompilesAsync(original);
        var before = await CompilerSuppliedValuesAsync(original);
        static object LineOf(string source, string text) =>
            Array.FindIndex(source.Split('\n'), line => line.Contains(text, StringComparison.Ordinal)) + 1;
        before.ShouldBe(
        [
            ("Callers.cs", "line", LineOf(callers, "return Stamp();")),
            ("Callers.cs", "Dispose", LineOf(callers, "using var resource")),
            ("Consumer.Forward.cs", "line", LineOf(forward, "this(7, AtLine(path))")),
            ("Consumer.Forward.cs", "line", LineOf(forward, "_ = AtLine(path) +")),
            ("Consumer.Forward.cs", "member", ".ctor"),
            ("Consumer.Forward.cs", "expr", "path.Length")
        ], "every compiler-supplied witness must be present before planning");

        var plan = await new StaticDependencyIntroductionService().PrepareAsync(original, fixture.Request);

        plan.Status.ShouldBe(StaticDependencyPlanStatus.Prepared,
            "caller information the introduction leaves unchanged must not be refused");
        var candidate = plan.Changes.ChangedSolution.ShouldNotBeNull();
        await StaticDependencyReuseFixture.AssertCompilesAsync(candidate);
        plan.Documents.Select(change => Path.GetFileName(change.Path)).ShouldContain("Callers.cs");
        plan.Documents.Select(change => Path.GetFileName(change.Path)).ShouldContain("Consumer.Forward.cs");
        (await CompilerSuppliedValuesAsync(candidate)).ShouldBe(before,
            "the candidate must keep every compiler-supplied value");
        // The root constructor reads a file named after the forwarded line, so a moved line fails the run.
        await AssertSameRunAsync(original, Published(original, plan), "compiler-supplied values must not change at run time",
            CallersProbe.Replace("return Callers.First(", "return Callers.Stamped() + \"|\" + Callers.First(", StringComparison.Ordinal),
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["data"] = "D",
                ["data-root"] = "R",
                [$"data{LineOf(forward, "this(7, AtLine(path))")}-root"] = "L"
            });
    }

    // The candidate as a host would write it: the original with each published document's text.
    internal static Solution Published(Solution original, StaticDependencyIntroductionPlan plan)
    {
        var published = original;
        foreach (var change in plan.Documents)
            published = published.WithDocumentText(
                StaticDependencyReuseFixture.Document(published, Path.GetFileName(change.Path)).Id, SourceText.From(change.After));
        return published;
    }

    [Fact]
    public async Task blocks_selected_call_passed_to_a_caller_argument_expression_parameter()
    {
        var forward = Forward
            .Replace("_ = forwarded;", "_ = Expr(System.IO.File.ReadAllText(path));", StringComparison.Ordinal)
            .Replace("    internal Consumer(bool flag)",
                "    private static string Expr(string value,\n" +
                "        [System.Runtime.CompilerServices.CallerArgumentExpression(\"value\")] string expr = \"\") => expr;\n" +
                "    internal Consumer(bool flag)", StringComparison.Ordinal);
        forward.ShouldContain("_ = Expr(System.IO.File.ReadAllText(path));");
        using var fixture = await CreateAsync(overrides: new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["Consumer.Forward.cs"] = forward
        });
        var original = fixture.Solution;
        await StaticDependencyReuseFixture.AssertCompilesAsync(original);
        (await CompilerSuppliedValuesAsync(original)).ShouldContain(
            ("Consumer.Forward.cs", "expr", (object?)"System.IO.File.ReadAllText(path)"));

        var plan = await new StaticDependencyIntroductionService().PrepareAsync(original, fixture.Request);

        plan.Status.ShouldBe(StaticDependencyPlanStatus.Blocked,
            "mapping the call would change the text the compiler passes as the caller argument expression");
        ShouldBlockWith(plan.Sites, ["introduction.compiler-arguments", "introduction.compiler-defaults"],
            "CallerArgumentExpression of a selected call");
        plan.Documents.ShouldBeEmpty();
        plan.Changes.HasChanges.ShouldBeFalse();
        await fixture.AssertUntouchedAsync();
    }

    [Fact]
    public async Task blocks_forwarding_initializer_that_names_the_consumer_type()
    {
        var forward = Forward.Replace("this(flag ? \"yes\" : \"no\")", "this(flag ? nameof(Consumer) : \"no\")",
            StringComparison.Ordinal);
        forward.ShouldNotBe(Forward);
        using var fixture = await CreateAsync(overrides: new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["Consumer.Forward.cs"] = forward
        });
        var original = fixture.Solution;
        await StaticDependencyReuseFixture.AssertCompilesAsync(original);
        var before = await ConstructorAsync(original, "Consumer.Forward.cs", UncalledId);
        var nameOf = before.Syntax.Initializer.ShouldNotBeNull().DescendantNodes()
            .OfType<InvocationExpressionSyntax>().ShouldHaveSingleItem();
        before.Model.GetOperation(nameOf).ShouldBeAssignableTo<INameOfOperation>()!
            .ConstantValue.Value.ShouldBe("Consumer");
        var typeName = nameOf.ArgumentList.Arguments.ShouldHaveSingleItem().Expression;

        var plan = await new StaticDependencyIntroductionService().PrepareAsync(original, fixture.Request);

        // The this(...) keyword is the only admitted type reference in an initializer; a nameof
        // of the consumer type is refused like any other type use outside known creations.
        plan.Status.ShouldBe(StaticDependencyPlanStatus.Blocked);
        ShouldBlockWith(plan.Sites, ["introduction.type-use"], "nameof(Consumer) in a this(...) initializer");
        plan.Sites.ShouldContain(site => site.Code ==
            $"introduction.type-use:{fixture.PathFor("Consumer.Forward.cs")}:{typeName.SpanStart}");
        plan.Documents.ShouldBeEmpty();
        plan.Changes.HasChanges.ShouldBeFalse();
        await fixture.AssertUntouchedAsync();
    }

    [Fact]
    public async Task rejects_rebound_params_element_types_around_selected_call()
    {
        var cases = new[]
        {
            (Name: "params array", Original: "string[]", Rebound: "object[]", Version: LanguageVersion.CSharp12,
                Kind: ArgumentKind.ParamArray),
            (Name: "params collection", Original: "System.ReadOnlySpan<string>",
                Rebound: "System.ReadOnlySpan<object>", Version: LanguageVersion.CSharp13,
                Kind: ArgumentKind.ParamCollection)
        };
        foreach (var (name, originalType, reboundType, version, kind) in cases)
        {
            var root = Root.Replace("_initial = FileAlias.ReadAllText(path: path + \"-root\");",
                "_initial = Join(FileAlias.ReadAllText(path: path + \"-root\"));\n" +
                $"        static string Join(params {originalType} values) => values.Length.ToString();",
                StringComparison.Ordinal);
            root.ShouldNotBe(Root, name);
            using var fixture = await CreateAsync(overrides: new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["Consumer.cs"] = root
            }, languageVersion: version);
            var original = fixture.Solution;
            var constructor = await ConstructorAsync(original, "Consumer.cs", RootId);
            var join = constructor.Syntax.Body.ShouldNotBeNull().DescendantNodes().OfType<InvocationExpressionSyntax>()
                .Single(call => call.Expression.ToString() == "Join");
            constructor.Model.GetOperation(join).ShouldBeAssignableTo<IInvocationOperation>()!
                .Arguments.ShouldHaveSingleItem().ArgumentKind.ShouldBe(kind, name);
            var plan = await new StaticDependencyIntroductionService().PrepareAsync(original, fixture.Request);
            plan.Status.ShouldBe(StaticDependencyPlanStatus.Prepared, name);
            var (closure, mapped) = await MappedClosureAsync(fixture, plan.Changes.ChangedSolution.ShouldNotBeNull());

            var document = StaticDependencyReuseFixture.Document(mapped, "Consumer.cs");
            var documentRoot = (await document.GetSyntaxRootAsync()).ShouldNotBeNull();
            var parameter = documentRoot.DescendantNodes().OfType<LocalFunctionStatementSyntax>().ShouldHaveSingleItem()
                .ParameterList.Parameters.ShouldHaveSingleItem();
            var corrupted = mapped.WithDocumentSyntaxRoot(document.Id, documentRoot.ReplaceNode(parameter.Type!,
                SyntaxFactory.ParseTypeName(reboundType).WithTriviaFrom(parameter.Type!)));
            await StaticDependencyReuseFixture.AssertCompilesAsync(corrupted);

            var result = await closure.VerifyAsync(corrupted, CancellationToken.None);

            ShouldBlockWith(result.Blockers, ["introduction.compiler-arguments"],
                "rebinding the " + name + " element type around the selected call must block");
            result.Blockers.ShouldContain(site => site.Code ==
                $"introduction.compiler-arguments:{document.FilePath}:{join.SpanStart}",
                "the blocker must point at the first original invocation whose implicit argument changed");
            result.Changes.ShouldBeEmpty(name);
            await fixture.AssertUntouchedAsync();
        }
    }

    [Fact]
    public async Task rejects_dynamic_calls_whose_type_arguments_or_argument_types_rebind()
    {
        var cases = new[]
        {
            (Name: "type argument", Call: ".Trim<Tag>()"),
            (Name: "argument type", Call: ".Trim(default(Tag))")
        };
        foreach (var (name, call) in cases)
        {
            var root = "using Tag = Fixture.LeftTag;\n" + Root.Replace(
                    "_initial = FileAlias.ReadAllText(path: path + \"-root\");",
                    "_initial = ((dynamic)FileAlias.ReadAllText(path: path + \"-root\"))" + call + ";",
                    StringComparison.Ordinal)
                + "\ninternal sealed class LeftTag { }\ninternal sealed class RightTag { }\n";
            root.ShouldContain(call, Case.Sensitive, name);
            using var fixture = await CreateAsync(overrides: new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["Consumer.cs"] = root
            }, dynamicBinder: true);
            var original = fixture.Solution;
            var plan = await new StaticDependencyIntroductionService().PrepareAsync(original, fixture.Request);
            plan.Status.ShouldBe(StaticDependencyPlanStatus.Prepared, name);
            var (closure, mapped) = await MappedClosureAsync(fixture, plan.Changes.ChangedSolution.ShouldNotBeNull());

            var document = StaticDependencyReuseFixture.Document(mapped, "Consumer.cs");
            var documentRoot = (await document.GetSyntaxRootAsync()).ShouldNotBeNull();
            var alias = documentRoot.DescendantNodes().OfType<UsingDirectiveSyntax>()
                .Single(directive => directive.Alias?.Name.Identifier.ValueText == "Tag");
            var corrupted = mapped.WithDocumentSyntaxRoot(document.Id, documentRoot.ReplaceNode(alias.Name!,
                SyntaxFactory.ParseName("Fixture.RightTag").WithTriviaFrom(alias.Name!)));
            await StaticDependencyReuseFixture.AssertCompilesAsync(corrupted);
            var corruptedRoot = (await StaticDependencyReuseFixture.Document(corrupted, "Consumer.cs")
                .GetSyntaxRootAsync()).ShouldNotBeNull();
            corruptedRoot.DescendantNodes().OfType<InvocationExpressionSyntax>()
                .ShouldContain(node => node.ToString().EndsWith(call, StringComparison.Ordinal),
                    "the dynamic call syntax itself must not change: " + name);

            var result = await closure.VerifyAsync(corrupted, CancellationToken.None);

            ShouldBlockWith(result.Blockers, ["introduction.compiler-arguments"],
                "a dynamic " + name + " that binds to a different type must block");
            result.Changes.ShouldBeEmpty(name);
            await fixture.AssertUntouchedAsync();
        }
    }

    // Rebuilds the planner's verified candidate through the closure, with the mapped calls
    // annotated as the service annotates them, so a test can corrupt it before VerifyAsync.
    internal static async Task<(StaticDependencyIntroductionClosure Closure, Solution Mapped)> MappedClosureAsync(
        StaticDependencyReuseFixture fixture, Solution prepared)
    {
        var original = fixture.Solution;
        var compilation = await StaticDependencyReuseFixture.AssertCompilesAsync(original);
        var acquired = await StaticDependencyPreparation.AcquireAsync(original, fixture.Request.Selection,
            fixture.Request.ExpectedSourceFingerprint, CancellationToken.None);
        acquired.Blockers.ShouldBeEmpty();
        var receiver = compilation.GetTypeByMetadataName("Fixture.IReader").ShouldNotBeNull();
        var callerParameters = fixture.Request.Callers.Select(binding =>
            DocumentationCommentId.GetSymbolsForDeclarationId(binding.MethodDocumentationId, compilation)
                .OfType<IMethodSymbol>().ShouldHaveSingleItem().Parameters[binding.ParameterOrdinal]).ToArray();
        var closure = new StaticDependencyIntroductionClosure(acquired.Preparation.ShouldNotBeNull(), fixture.Request,
            receiver);
        (await closure.AnalyzeAsync(callerParameters, CancellationToken.None)).ShouldBeEmpty();
        var mapped = await closure.IntroduceAsync(original, CancellationToken.None);
        var annotations = new List<SyntaxAnnotation>();
        foreach (var file in new[] { "Consumer.cs", "Consumer.Forward.cs" })
        {
            var document = StaticDependencyReuseFixture.Document(mapped, file);
            var sourceRoot = (await document.GetSyntaxRootAsync()).ShouldNotBeNull();
            var sourceInvocation = sourceRoot.DescendantNodes().OfType<InvocationExpressionSyntax>()
                .Single(call => call.Expression.ToString() is "FileAlias.ReadAllText" or "System.IO.File.ReadAllText");
            var preparedRoot = (await StaticDependencyReuseFixture.Document(prepared, file).GetSyntaxRootAsync())
                .ShouldNotBeNull();
            var mappedInvocation = preparedRoot.DescendantNodes().OfType<InvocationExpressionSyntax>()
                .Single(call => call.Expression.ToString() == "this._reader.ReadAllText");
            var annotation = new SyntaxAnnotation();
            annotations.Add(annotation);
            mapped = mapped.WithDocumentSyntaxRoot(document.Id, sourceRoot.ReplaceNode(sourceInvocation,
                mappedInvocation.WithTriviaFrom(sourceInvocation).WithAdditionalAnnotations(annotation)));
        }
        closure.RecordSelectedCalls(annotations);
        await StaticDependencyReuseFixture.AssertCompilesAsync(mapped);
        (await closure.VerifyAsync(mapped, CancellationToken.None)).Blockers
            .ShouldBeEmpty("the clean mapped control must verify before any corruption");
        return (closure, mapped);
    }

    // Compiler-supplied caller information in Callers.cs and Consumer.Forward.cs, in document
    // order: omitted default arguments by parameter name, then each using declaration's
    // Dispose line, which the compiler supplies from the declaration's own line.
    private static async Task<(string File, string Name, object? Value)[]> CompilerSuppliedValuesAsync(
        Solution solution)
    {
        var values = new List<(string File, string Name, object? Value)>();
        foreach (var file in new[] { "Callers.cs", "Consumer.Forward.cs" })
        {
            var document = StaticDependencyReuseFixture.Document(solution, file);
            var root = (await document.GetSyntaxRootAsync()).ShouldNotBeNull();
            var model = (await document.GetSemanticModelAsync()).ShouldNotBeNull();
            values.AddRange(root.DescendantNodes()
                .Select(node => model.GetOperation(node))
                .Where(operation => operation is { Parent: null }).Distinct()
                .SelectMany(operation => operation!.DescendantsAndSelf())
                .OfType<IArgumentOperation>()
                .Where(argument => argument.ArgumentKind == ArgumentKind.DefaultValue)
                .Select(argument => (file, argument.Parameter!.Name, argument.Value.ConstantValue.Value)));
            values.AddRange(root.DescendantNodes().OfType<LocalDeclarationStatementSyntax>()
                .Where(declaration => declaration.UsingKeyword != default)
                .Select(declaration => (file, "Dispose",
                    (object?)(declaration.GetLocation().GetLineSpan().StartLinePosition.Line + 1))));
        }
        return values.ToArray();
    }

    private static (string Path, int SpanStart, string? OriginalId, string CandidateId)[] ClosureRecords(
        StaticDependencyIntroductionPlan plan, StaticDependencyClosureChangeKind kind) => Ordered(plan.Closure
        .Where(change => change.Kind == kind)
        .Select(change => (change.Path, change.SpanStart, change.OriginalSymbolDocumentationId,
            change.CandidateSymbolDocumentationId)));

    private static (string Path, int SpanStart, string? OriginalId, string CandidateId)[] Ordered(
        IEnumerable<(string Path, int SpanStart, string? OriginalId, string CandidateId)> records) => records
        .OrderBy(record => record.Path, StringComparer.Ordinal)
        .ThenBy(record => record.SpanStart)
        .ToArray();

    // Calls the bound callers, which reach every constructor the introduction changes. %DATA% names
    // a folder holding the files those constructors read.
    internal const string CallersProbe = """
        namespace Fixture;
        internal static class RunProbe
        {
            internal static string Run()
            {
                var path = System.IO.Path.Combine(@"%DATA%", "data");
                IReader reader = new BclReader();
                return Callers.First(3, reader, path) + "|" + Callers.Second(reader, path);
            }
        }
        """;

    private static readonly Dictionary<string, string> CallersProbeFiles = new(StringComparer.Ordinal)
    {
        ["data"] = "D",
        ["data-root"] = "R",
        ["settings.json"] = "S"
    };

    // Runs a probe against the original and the published program and requires the same result,
    // so an admitted candidate is shown to behave as the original rather than merely to compile.
    // The probe is added only to the programs it runs, never to the solution the planner sees.
    internal static async Task AssertSameRunAsync(Solution original, Solution published, string because,
        string probe = CallersProbe, IReadOnlyDictionary<string, string>? files = null)
    {
        var folder = Path.Combine(Path.GetTempPath(), "rt153-run-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            foreach (var (name, text) in files ?? CallersProbeFiles)
                await File.WriteAllTextAsync(Path.Combine(folder, name), text);
            var source = probe.Replace("%DATA%", folder, StringComparison.Ordinal);
            var before = await RunProbeAsync(WithProbe(original, source), "Fixture.RunProbe");
            var after = await RunProbeAsync(WithProbe(published, source), "Fixture.RunProbe");
            before.ShouldNotBeNull(because);
            after.ShouldBe(before, because);
        }
        finally
        {
            TestDirectories.DeleteRecursive(folder);
        }

        static Solution WithProbe(Solution solution, string source) => solution.AddDocument(
            DocumentId.CreateNewId(solution.Projects.Single(project => project.Name == ProjectName).Id),
            "RunProbe.cs", SourceText.From(source));
    }

    // Emits the project into a collectible context and returns what the probe's static Run returns.
    internal static async Task<object?> RunProbeAsync(Solution solution, string probeType = "Fixture.Probe")
    {
        var compilation = await StaticDependencyReuseFixture.AssertCompilesAsync(solution);
        using var image = new MemoryStream();
        var emitted = compilation.Emit(image);
        emitted.Success.ShouldBeTrue(string.Join("; ", emitted.Diagnostics));
        image.Position = 0;
        var context = new AssemblyLoadContext("static-dependency-probe", isCollectible: true);
        try
        {
            return context.LoadFromStream(image).GetType(probeType, throwOnError: true).ShouldNotBeNull()
                .GetMethod("Run", BindingFlags.Static | BindingFlags.NonPublic).ShouldNotBeNull()
                .Invoke(null, null);
        }
        finally
        {
            context.Unload();
        }
    }

    // Pins the exact set of refusal reasons, so a test cannot pass on an unrelated blocker.
    internal static void ShouldBlockWith(IEnumerable<StaticDependencySite> sites, string[] kinds, string because) =>
        BlockerKinds(sites).ShouldBe(kinds.Order(StringComparer.Ordinal).ToArray(), because);

    internal static async Task<StaticDependencyReuseFixture> CreateAsync(
        IReadOnlyDictionary<string, string>? overrides = null, LanguageVersion languageVersion = LanguageVersion.CSharp12,
        bool requireComplete = true, bool requireCompilation = true,
        IReadOnlyDictionary<string, string>? sources = null, bool aliasedReferences = false,
        bool allowUnsafe = false, bool dynamicBinder = false,
        IEnumerable<KeyValuePair<string, string>>? features = null, string sourceId = SourceId, string targetId = TargetId)
    {
        var sourceFiles = sources is null ? new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["Contracts.cs"] = StaticDependencyReuseFixture.Contracts,
            ["Consumer.cs"] = Root,
            ["Consumer.Forward.cs"] = Forward,
            ["Consumer.Entry.cs"] = Entry,
            ["Callers.cs"] = Callers
        } : new Dictionary<string, string>(sources, StringComparer.Ordinal);
        if (overrides is not null)
            foreach (var (name, source) in overrides)
                sourceFiles[name] = source;
        var root = Path.Combine(Path.GetTempPath(), "rt153-chain-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        foreach (var name in sourceFiles.Keys.ToArray())
            sourceFiles[name] = sourceFiles[name].Replace("%ROOT%", root, StringComparison.Ordinal);
        foreach (var (name, source) in sourceFiles)
            await File.WriteAllTextAsync(Path.Combine(root, name), source);
        await File.WriteAllTextAsync(Path.Combine(root, ProjectName + ".csproj"), "<Project />");
        var workspace = StaticDependencyReuseFixture.CreateWorkspace(root, sourceFiles);
        try
        {
            var solution = workspace.CurrentSolution;
            if (dynamicBinder)
            {
                var projectId = solution.ProjectIds.Single();
                solution = solution.AddMetadataReference(projectId,
                    MetadataReference.CreateFromFile(typeof(Microsoft.CSharp.RuntimeBinder.Binder).Assembly.Location))
                    .AddMetadataReference(projectId,
                        MetadataReference.CreateFromFile(typeof(System.Linq.Expressions.Expression).Assembly.Location));
                workspace.TryApplyChanges(solution).ShouldBeTrue();
                solution = workspace.CurrentSolution;
            }
            if (aliasedReferences)
            {
                var projectId = solution.ProjectIds.Single();
                var frameworkReferences = solution.GetProject(projectId).ShouldNotBeNull().MetadataReferences;
                foreach (var alias in new[] { "Left", "Right" })
                {
                    var assemblyPath = Path.Combine(root, alias + ".dll");
                    var aliasCompilation = CSharpCompilation.Create("Shared" + alias,
                        [CSharpSyntaxTree.ParseText(allowUnsafe
                            ? "namespace Shared; public struct Token { }"
                            : "namespace Shared; public sealed class Token { }")],
                        frameworkReferences, new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
                    using (var stream = File.Create(assemblyPath))
                    {
                        var emitted = aliasCompilation.Emit(stream);
                        emitted.Success.ShouldBeTrue(string.Join("; ", emitted.Diagnostics));
                    }
                    solution = solution.AddMetadataReference(projectId, MetadataReference.CreateFromFile(assemblyPath,
                        new MetadataReferenceProperties(MetadataImageKind.Assembly,
                            aliases: ImmutableArray.Create(alias))));
                }
                workspace.TryApplyChanges(solution).ShouldBeTrue();
                solution = workspace.CurrentSolution;
            }
            if (allowUnsafe)
            {
                var project = solution.Projects.Single();
                var options = (CSharpCompilationOptions)project.CompilationOptions.ShouldNotBeNull();
                solution = solution.WithProjectCompilationOptions(project.Id, options.WithAllowUnsafe(true));
                workspace.TryApplyChanges(solution).ShouldBeTrue();
                solution = workspace.CurrentSolution;
            }
            if (languageVersion != LanguageVersion.CSharp12 || features is not null)
            {
                var project = solution.Projects.Single();
                solution = solution.WithProjectParseOptions(project.Id,
                    new CSharpParseOptions(languageVersion).WithFeatures(features ?? []));
                workspace.TryApplyChanges(solution).ShouldBeTrue();
                solution = workspace.CurrentSolution;
            }
            var compilation = requireCompilation
                ? await StaticDependencyReuseFixture.AssertCompilesAsync(solution)
                : (await solution.Projects.Single().GetCompilationAsync()).ShouldNotBeNull();
            await ExplicitWorkspaceAcquisition.AttachAsync(solution, [ProjectName]);
            if (requireComplete)
                await StaticDependencyReuseFixture.AssertCompleteAsync(solution);
            var source = DocumentationCommentId.GetSymbolsForDeclarationId(sourceId, compilation).ShouldHaveSingleItem();
            var target = DocumentationCommentId.GetSymbolsForDeclarationId(targetId, compilation).ShouldHaveSingleItem();
            var mapping = new StaticDependencyIntroductionMapping("rt.static-dependency.mapping.v1",
                new StaticDependencySymbol(sourceId, source.ContainingAssembly.Identity.ToString()),
                new StaticDependencySymbol("T:Fixture.IReader", target.ContainingAssembly.Identity.ToString()),
                new StaticDependencySymbol(targetId, target.ContainingAssembly.Identity.ToString()),
                new StaticDependencyPreconditions(
                    "Assign the caller reader before the root constructor body executes.",
                    "Callers guarantee reader lifetime covers the constructed instance.",
                    "Callers guarantee their supplied reader is non-null.",
                    "The adapter forwards the exact BCL overload and exceptions.",
                    "The adapter preserves the BCL one-string encoding behavior.",
                    "Both synchronous contracts have no cancellation parameter.",
                    "The adapter retains no resources.",
                    ["Controlled adapter source; caller availability, lifetime and non-null are declared preconditions."]));
            var projectPath = Path.Combine(root, ProjectName + ".csproj");
            StaticDependencyCallerParameter[] callers =
            [
                new(projectPath, "M:Fixture.Callers.First(System.Int32,Fixture.IReader,System.String)", 1),
                new(projectPath, "M:Fixture.Callers.Second(Fixture.IReader,System.String)", 0),
                new(projectPath, "M:Fixture.Callers.Third(Fixture.IReader)", 0)
            ];
            var request = new StaticDependencyIntroductionRequest(mapping,
                new StaticDependencySelection(projectPath, ConsumerId), await SolutionRevision.ComputeAsync(solution),
                "_reader", "reader", callers);
            return new StaticDependencyReuseFixture(workspace, solution, root, sourceFiles, request,
                WorkspaceAcquisitionRegistry.Get(workspace).Receipt);
        }
        catch
        {
            workspace.Dispose();
            TestDirectories.DeleteRecursive(root);
            throw;
        }
    }

    private static async Task<(ConstructorDeclarationSyntax Syntax, SemanticModel Model)> ConstructorAsync(
        Solution solution, string file, string documentationId)
    {
        var document = StaticDependencyReuseFixture.Document(solution, file);
        var root = (await document.GetSyntaxRootAsync()).ShouldNotBeNull();
        var model = (await document.GetSemanticModelAsync()).ShouldNotBeNull();
        var syntax = root.DescendantNodes().OfType<ConstructorDeclarationSyntax>()
            .Single(node => model.GetDeclaredSymbol(node)?.GetDocumentationCommentId() == documentationId);
        return (syntax, model);
    }

    private static async Task<(ObjectCreationExpressionSyntax Syntax, IObjectCreationOperation Operation)[]> CreationsAsync(
        Solution solution)
    {
        var document = StaticDependencyReuseFixture.Document(solution, "Callers.cs");
        var root = (await document.GetSyntaxRootAsync()).ShouldNotBeNull();
        var model = (await document.GetSemanticModelAsync()).ShouldNotBeNull();
        return root.DescendantNodes().OfType<ObjectCreationExpressionSyntax>()
            .Select(node => (Syntax: node, Operation: model.GetOperation(node).ShouldBeAssignableTo<IObjectCreationOperation>()!))
            .ToArray();
    }
}
