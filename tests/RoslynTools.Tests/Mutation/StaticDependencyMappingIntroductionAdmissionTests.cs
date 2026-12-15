using System.Globalization;
using System.Reflection;
using System.Runtime.Loader;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;
using RoslynTools.Core;
using RoslynTools.Services;
using RoslynTools.Tests.Infrastructure;
using Shouldly;
using static RoslynTools.Tests.Mutation.StaticDependencyMappingIntroductionConstructorChainTests;

namespace RoslynTools.Tests.Mutation;

// What a constructor introduction admits or refuses around an otherwise valid chain. Each refusal pins
// its exact blocker kinds; each admission guards against a check that refuses harmless code.
public sealed class StaticDependencyMappingIntroductionAdmissionTests
{
    private const string CallerLine = "[System.Runtime.CompilerServices.CallerLineNumber] int line = 0";
    private const string ScannerHead = "namespace Fixture;\ninternal static class Scanner\n{\n";
    private const string InterceptorAttribute =
        "namespace System.Runtime.CompilerServices { internal sealed class InterceptsLocationAttribute : System.Attribute"
        + " { public InterceptsLocationAttribute(string filePath, int line, int character) { } } }\n";

    // Roslyn exposes no arguments for the calls these constructs lower to, so a moved CallerLineNumber
    // would change silently. Each probe sits below the field inserted into Consumer.cs.
    [Theory]
    [InlineData("list pattern indexer", "new Items() is [var line] ? line : -1", "[var line]", "compiler-pattern",
        "public int Length => 1; public int this[System.Index index, " + CallerLine + "] => line;")]
    [InlineData("slice pattern indexer", "new Items() is [.. var line] ? line : -1", ".. var line", "compiler-pattern",
        "public int Length => 1; public int this[System.Index index] => 0; public int this[System.Range range, " + CallerLine + "] => line;")]
    [InlineData("list pattern nested in a property pattern", "new Items() is { Self: [var line] } ? line : -1", "[var line]", "compiler-pattern",
        "public Items Self => this; public int Length => 1; public int this[System.Index index, " + CallerLine + "] => line;")]
    [InlineData("spread extension GetEnumerator", "((int[])[.. new Items()])[0]", ".. new Items()", "compiler-collection",
        "internal sealed class Cursor(int line) { private bool _done; public int Current => line; public bool MoveNext() => !_done && (_done = true); }\n}\n"
        + "internal static class ItemsExtensions\n{\n    public static Items.Cursor GetEnumerator(this Items items, " + CallerLine + ") => new(line);")]
    [InlineData("spread Dispose", "((int[])[.. new Items()]).Length + Items.Disposed", ".. new Items()", "compiler-collection",
        "internal static int Disposed; public Cursor GetEnumerator() => new();"
        + " internal ref struct Cursor { public int Current => 0; public bool MoveNext() => false; public void Dispose(" + CallerLine + ") => Disposed = line; }")]
    public async Task refuses_compiler_generated_calls_that_hide_caller_information(string name, string expression,
        string anchor, string kind, string members)
    {
        var source = Root + "\n" + HiddenCallProbe(expression, members);
        using var fixture = await CreateAsync(Override("Consumer.cs", source));
        // The refusal is only justified if the compiler really passes the line to the hidden call.
        var lower = fixture.Solution.WithDocumentText(StaticDependencyReuseFixture.Document(fixture.Solution, "Consumer.cs").Id,
            SourceText.From("\n" + source));
        (await RunProbeAsync(lower)).ShouldBe(await RunProbeAsync(fixture.Solution) + 1, name);

        var plan = await PrepareAsync(fixture);

        await AssertRefusedAsync(fixture, plan, ["introduction." + kind], name);
        plan.Sites.ShouldContain(site => site.Code ==
            $"introduction.{kind}:{fixture.PathFor("Consumer.cs")}:{source.IndexOf(anchor, StringComparison.Ordinal)}", name);
    }

    [Theory]
    [InlineData("list and slice patterns without caller information", "new Items() is [var first, .. var rest] ? first + rest : -1",
        "public int Length => 1; public int this[System.Index index, int line = 0] => line; public int this[System.Range range, int line = 0] => line;")]
    [InlineData("slice that never reads its caller-information indexer", "new Items() is [..] ? 1 : -1",
        "public int Length => 1; public int this[System.Index index] => 0; public int this[System.Range range, " + CallerLine + "] => line;")]
    [InlineData("spread without caller information", "((int[])[.. new Items()]).Length",
        "public System.Collections.Generic.IEnumerator<int> GetEnumerator() => ((System.Collections.Generic.IEnumerable<int>)System.Array.Empty<int>()).GetEnumerator();")]
    public async Task prepares_patterns_and_spreads_without_hidden_caller_information(string name, string expression,
        string members)
    {
        using var fixture = await CreateAsync(Override("Consumer.cs", Root + "\n" + HiddenCallProbe(expression, members)));

        await AssertPreparedAsync(fixture, name);
    }

    private static string HiddenCallProbe(string expression, string members) =>
        "internal static class Probe\n{\n    internal static int Run() => " + expression + ";\n}\n"
        + "internal sealed class Items\n{\n    " + members + "\n}\n";

    private static async Task<int> RunProbeAsync(Solution solution)
    {
        var compilation = await StaticDependencyReuseFixture.AssertCompilesAsync(solution);
        using var image = new MemoryStream();
        var emitted = compilation.Emit(image);
        emitted.Success.ShouldBeTrue(string.Join("; ", emitted.Diagnostics));
        image.Position = 0;
        var context = new AssemblyLoadContext("hidden-call-probe", isCollectible: true);
        try
        {
            return context.LoadFromStream(image).GetType("Fixture.Probe", throwOnError: true).ShouldNotBeNull()
                .GetMethod("Run", BindingFlags.Static | BindingFlags.NonPublic).ShouldNotBeNull()
                .Invoke(null, null).ShouldBeOfType<int>();
        }
        finally
        {
            context.Unload();
        }
    }

    [Theory]
    [InlineData("Type.Assembly handed to other code",
        "internal static string Go() => Use(typeof(Scanner).Assembly);\n    private static string Use(object value) => value.ToString()!;", "Assembly)")]
    [InlineData("Type.Assembly read by a property pattern",
        "internal static object? Go(System.Type type) => type is { Assembly: var found } ? found : null;", "Assembly: var found")]
    [InlineData("Assembly activation through dynamic",
        "internal static object Go() { dynamic assembly = typeof(Scanner).Assembly; return assembly.CreateInstance(\"Fixture.Consumer\"); }", "Assembly;")]
    [InlineData("assemblies from a load context",
        "internal static object Go() => System.Runtime.Loader.AssemblyLoadContext.Default.Assemblies;", "Assemblies;")]
    [InlineData("assembly parameter handed to other code",
        "internal static string Go(System.Reflection.Assembly plugin) => Use(plugin);\n    private static string Use(object value) => value.ToString()!;", "plugin);")]
    [InlineData("assembly bound by a type pattern",
        "internal static string Go(object value) => value is System.Reflection.Assembly plugin ? Use(plugin) : \"\";\n    private static string Use(object value) => value.ToString()!;", "plugin) :")]
    [InlineData("array of loaded assemblies",
        "internal static object Go() => System.AppDomain.CurrentDomain.GetAssemblies();", "GetAssemblies")]
    [InlineData("AppDomain activation by name",
        "internal static object? Go() => System.AppDomain.CurrentDomain.CreateInstanceAndUnwrap(\"ExplicitReuse\", \"Fixture.Consumer\");", "CreateInstanceAndUnwrap")]
    [InlineData("constructor accessor by type name",
        "[System.Runtime.CompilerServices.UnsafeAccessor(System.Runtime.CompilerServices.UnsafeAccessorKind.Constructor)]\n"
        + "    [return: System.Runtime.CompilerServices.UnsafeAccessorType(\"Fixture.Consumer\")]\n"
        + "    internal static extern object Go();", "UnsafeAccessorType(")]
    [InlineData("Type.GetType", "internal static object? Go() => System.Type.GetType(\"Fixture.Consumer\");", "GetType(")]
    [InlineData("type that declares a nested type",
        "internal static object? Go(System.Type type) => type.DeclaringType;", "DeclaringType;")]
    [InlineData("RuntimeHelpers.GetUninitializedObject",
        "internal static object Go(System.Type type) => System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(type);", "GetUninitializedObject")]
    [InlineData("late-bound Activator",
        "internal static object Go(dynamic type) => System.Activator.CreateInstance(type);", "CreateInstance(")]
    [InlineData("reflection field", "internal static object Go() => System.Reflection.Missing.Value;", "Value;")]
    [InlineData("reflection object behind a framework property",
        "internal static string Go(System.Type type) => Use(type.GetProperty(\"Length\")!.DeclaringType!);\n    private static string Use(object value) => value.ToString()!;", "DeclaringType!)")]
    [InlineData("reflection event",
        "internal static void Go(System.Reflection.Assembly source, System.Reflection.ModuleResolveEventHandler handler) { source.ModuleResolve += handler; }", "ModuleResolve +=")]
    public async Task refuses_source_visible_runtime_activation(string name, string member, string anchor)
    {
        var source = ScannerHead + "    " + member + "\n}\n";
        using var fixture = await CreateAsync(Override("Scanner.cs", source), dynamicBinder: true);

        var plan = await PrepareAsync(fixture);

        await AssertRefusedAsync(fixture, plan, ["introduction.reflection"], name);
        plan.Sites.ShouldContain(site => site.Code ==
            $"introduction.reflection:{fixture.PathFor("Scanner.cs")}:{source.IndexOf(anchor, StringComparison.Ordinal)}", name);
    }

    // The framework types below are absent from the fixture's references, so the probes declare them.
    [Theory]
    [InlineData("System.Runtime.Serialization", "FormatterServices")]
    [InlineData("Microsoft.Extensions.DependencyInjection", "ActivatorUtilities")]
    public async Task refuses_activation_helpers_by_their_full_name(string space, string helper)
    {
        var source = $"namespace {space} {{ public static class {helper} {{ public static object Make(System.Type type) => null!; }} }}\n"
            + $"namespace Fixture {{ internal static class Scanner {{ internal static object Go(System.Type type) => {space}.{helper}.Make(type); }} }}\n";
        using var fixture = await CreateAsync(Override("Scanner.cs", source));

        var plan = await PrepareAsync(fixture);

        await AssertRefusedAsync(fixture, plan, ["introduction.reflection"], helper);
    }

    [Theory]
    [InlineData("SDK-generated assembly attributes", """
        using System;
        using System.Reflection;
        [assembly: System.Reflection.AssemblyCompanyAttribute("ExplicitReuse")]
        [assembly: System.Reflection.AssemblyConfigurationAttribute("Debug")]
        [assembly: System.Reflection.AssemblyFileVersionAttribute("1.0.0.0")]
        [assembly: System.Reflection.AssemblyInformationalVersionAttribute("1.0.0")]
        [assembly: System.Reflection.AssemblyProductAttribute("ExplicitReuse")]
        [assembly: System.Reflection.AssemblyTitleAttribute("ExplicitReuse")]
        [assembly: System.Reflection.AssemblyVersionAttribute("1.0.0.0")]
        """)]
    [InlineData("type name of a known type", ScannerHead + "    internal static string Category => typeof(Scanner).Name;\n}")]
    [InlineData("type name of an exception", ScannerHead + "    internal static string Of(System.Exception error) => error.GetType().Name;\n}")]
    [InlineData("descriptive type properties", ScannerHead
        + "    internal static string? Of<T>() => typeof(T).IsValueType ? typeof(T).FullName : typeof(T).Namespace;\n}")]
    [InlineData("reflection enum value", ScannerHead
        + "    internal static int Flags => (int)System.Reflection.BindingFlags.Public;\n}")]
    [InlineData("reflection attribute with a named argument", ScannerHead
        + "    [System.Reflection.Obfuscation(Exclude = true)] internal static int Kept => 1;\n}")]
    [InlineData("app domain without activation", ScannerHead
        + "    internal static string Folder => System.AppDomain.CurrentDomain.BaseDirectory;\n}")]
    public async Task prepares_reflection_that_cannot_reach_a_constructor(string name, string source)
    {
        using var fixture = await CreateAsync(Override("Other.cs", source));

        await AssertPreparedAsync(fixture, name);
    }

    // A block whose only statement is wide is stored differently by the parser and by a rewritten tree,
    // although both print the same text.
    [Theory]
    [InlineData("method", "Consumer.Entry.cs", "    internal string Read(string path)",
        "    internal string Load(string name)\n    {\n        return System.IO.File.ReadAllText(System.IO.Path.Combine(\"settings\", name + \".json\"));\n    }\n    internal string Read(string path)")]
    [InlineData("try statement", "Consumer.Entry.cs", "    internal string Read(string path)",
        "    internal string Safe(string path)\n    {\n        try { return System.IO.File.ReadAllText(path); } catch (System.IO.IOException) { return \"\"; }\n    }\n    internal string Read(string path)")]
    [InlineData("conditional return", "Consumer.Entry.cs", "    internal string Read(string path)",
        "    internal string Maybe(string path)\n    {\n        return path.Length == 0 ? \"\" : System.IO.File.ReadAllText(path);\n    }\n    internal string Read(string path)")]
    [InlineData("forwarding constructor body", "Consumer.Forward.cs", "        var forwarded = System.IO.File.ReadAllText(path);\n        _ = forwarded;",
        "        _ = System.IO.File.ReadAllText(path).Trim().ToUpperInvariant() + path + path;")]
    [InlineData("caller", "Callers.cs", "        var consumer = new Consumer(code, path: path);\n        return consumer.Read(path);",
        "        try { var consumer = new Consumer(code, path: path); return consumer.Read(path); } catch (System.IO.IOException) { return \"\"; }")]
    public async Task prepares_wide_single_statement_blocks(string name, string file, string original, string replacement)
    {
        var template = file switch { "Consumer.Entry.cs" => Entry, "Consumer.Forward.cs" => Forward, _ => Callers };
        var source = template.Replace(original, replacement, StringComparison.Ordinal);
        source.ShouldNotBe(template, name);
        using var fixture = await CreateAsync(Override(file, source));

        await AssertPreparedAsync(fixture, name);
    }

    [Fact]
    public async Task refuses_published_text_that_has_syntax_errors_although_its_tree_matches()
    {
        using var fixture = await CreateAsync(Override("Consumer.Entry.cs", "// marker\n" + Entry));
        var (closure, mapped) = await MappedAsync(fixture);
        var (document, root) = await OpenAsync(mapped, "Consumer.Entry.cs");
        var marker = root.DescendantTrivia().First(trivia => trivia.IsKind(SyntaxKind.SingleLineCommentTrivia));
        // The tree holds a comment, but its text is a stray character, which the parser skips with an error.
        var corrupted = mapped.WithDocumentSyntaxRoot(document.Id, root.ReplaceTrivia(marker, SyntaxFactory.Comment("\\")));
        await StaticDependencyReuseFixture.AssertCompilesAsync(corrupted);
        var (_, corruptedRoot) = await OpenAsync(corrupted, "Consumer.Entry.cs");
        var reparsed = CSharpSyntaxTree.ParseText(corruptedRoot.ToFullString());
        reparsed.GetDiagnostics().ShouldContain(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        reparsed.GetRoot().DescendantNodesAndTokensAndSelf().Select(item => (item.RawKind, item.Span))
            .ShouldBe(corruptedRoot.DescendantNodesAndTokensAndSelf().Select(item => (item.RawKind, item.Span)),
                "only the syntax-error check can see this corruption");

        var result = await closure.VerifyAsync(corrupted, CancellationToken.None);

        ShouldBlockWith(result.Blockers, ["introduction.rendering"], "the printed text has a syntax error");
        result.Changes.ShouldBeEmpty();
    }

    [Fact]
    public async Task refuses_published_text_that_parses_to_a_different_tree_without_errors()
    {
        using var fixture = await CreateAsync();
        var (closure, mapped) = await MappedAsync(fixture);
        var (document, root) = await OpenAsync(mapped, "Consumer.Entry.cs");
        var sum = root.DescendantNodes().OfType<BinaryExpressionSyntax>().First();
        sum.ToString().ShouldBe("_initial + _code + path");
        var inner = (BinaryExpressionSyntax)sum.Left;
        // The tree means _initial + (_code + path), but without parentheses it prints the original text.
        var rotated = inner.WithRight(sum.WithLeft(inner.Right));
        rotated.ToString().ShouldBe(sum.ToString());
        var corrupted = mapped.WithDocumentSyntaxRoot(document.Id, root.ReplaceNode(sum, rotated));
        await StaticDependencyReuseFixture.AssertCompilesAsync(corrupted);

        var result = await closure.VerifyAsync(corrupted, CancellationToken.None);

        ShouldBlockWith(result.Blockers, ["introduction.rendering"], "the printed text regroups the expression");
        result.Changes.ShouldBeEmpty();
    }

    [Fact]
    public async Task refuses_published_text_that_gains_a_directive_its_tree_does_not_have()
    {
        using var fixture = await CreateAsync(Override("Consumer.Entry.cs", "// marker\n" + Entry));
        var (closure, mapped) = await MappedAsync(fixture);
        var (document, root) = await OpenAsync(mapped, "Consumer.Entry.cs");
        var marker = root.DescendantTrivia().First(trivia => trivia.IsKind(SyntaxKind.SingleLineCommentTrivia));
        // The tree holds a comment, but its text reads back as a directive that changes nullable analysis.
        var corrupted = mapped.WithDocumentSyntaxRoot(document.Id,
            root.ReplaceTrivia(marker, SyntaxFactory.Comment("#nullable disable")));
        await StaticDependencyReuseFixture.AssertCompilesAsync(corrupted);

        var result = await closure.VerifyAsync(corrupted, CancellationToken.None);

        ShouldBlockWith(result.Blockers, ["introduction.rendering"], "the printed text has a directive the verified tree lacks");
        result.Changes.ShouldBeEmpty();
    }

    [Fact]
    public async Task gives_an_aliased_type_use_one_blocker()
    {
        const string source = "using C = Fixture.Consumer;\nnamespace Fixture;\ninternal static class Other { internal static string Name() => nameof(C); }";
        using var fixture = await CreateAsync(Override("Other.cs", source));

        var plan = await PrepareAsync(fixture);

        await AssertRefusedAsync(fixture, plan, ["introduction.type-use"], "aliased consumer type");
        plan.Sites.Count(site => site.Code ==
            $"introduction.type-use:{fixture.PathFor("Other.cs")}:{source.IndexOf("C);", StringComparison.Ordinal)}").ShouldBe(1);
    }

    [Theory]
    [InlineData("__arglist(1, 2)")]
    [InlineData("__arglist()")]
    [InlineData("__arglist(System.IO.File.ReadAllText(path), path)")]
    public async Task prepares_arglist_calls_in_forwarding_bodies(string arguments)
    {
        // The last row makes the argument list own the body's selected call.
        var forward = Forward.Replace("        var forwarded = System.IO.File.ReadAllText(path);\n        _ = forwarded;",
                (arguments.Contains("ReadAllText", StringComparison.Ordinal) ? ""
                    : "        var forwarded = System.IO.File.ReadAllText(path);\n        _ = forwarded;\n")
                + "        Variable(" + arguments + ");", StringComparison.Ordinal)
            .Replace("    internal Consumer(bool flag)", "    private static void Variable(__arglist) { }\n    internal Consumer(bool flag)",
                StringComparison.Ordinal);
        forward.ShouldContain("Variable(" + arguments + ");");
        using var fixture = await CreateAsync(Override("Consumer.Forward.cs", forward));

        await AssertPreparedAsync(fixture, arguments);
    }

    [Fact]
    public async Task refuses_arglist_whose_argument_type_rebinds()
    {
        const string alias = "using Number = System.Int32;\n";
        var forward = alias + Forward.Replace("        _ = forwarded;", "        _ = forwarded;\n        Variable(__arglist((Number)1));",
                StringComparison.Ordinal)
            .Replace("    internal Consumer(bool flag)", "    private static void Variable(__arglist) { }\n    internal Consumer(bool flag)",
                StringComparison.Ordinal);
        using var fixture = await CreateAsync(Override("Consumer.Forward.cs", forward));
        var (closure, mapped) = await MappedAsync(fixture);
        var corrupted = await RebindAliasAsync(mapped, "Consumer.Forward.cs", "Number", "System.Int64");

        var result = await closure.VerifyAsync(corrupted, CancellationToken.None);

        ShouldBlockWith(result.Blockers, ["introduction.compiler-arguments"], "the argument's type changed under unchanged text");
    }

    // In a creation no enclosing invocation compares the packed arguments, so the argument list must.
    [Fact]
    public async Task refuses_arglist_that_loses_an_argument()
    {
        var forward = Forward.Replace("        _ = forwarded;", "        _ = forwarded;\n        _ = new Packer(__arglist(1, 2));",
                StringComparison.Ordinal)
            + "\ninternal sealed class Packer { public Packer(__arglist) { } }\n";
        using var fixture = await CreateAsync(Override("Consumer.Forward.cs", forward));
        var (closure, mapped) = await MappedAsync(fixture);
        var (document, root) = await OpenAsync(mapped, "Consumer.Forward.cs");
        var list = root.DescendantNodes().OfType<InvocationExpressionSyntax>()
            .Single(call => call.Expression.IsKind(SyntaxKind.ArgListExpression)).ArgumentList;
        var corrupted = mapped.WithDocumentSyntaxRoot(document.Id,
            root.ReplaceNode(list, list.WithArguments(list.Arguments.RemoveAt(1))));
        await StaticDependencyReuseFixture.AssertCompilesAsync(corrupted);

        var result = await closure.VerifyAsync(corrupted, CancellationToken.None);

        ShouldBlockWith(result.Blockers, ["introduction.compiler-arguments"], "an argument the call packs is gone");
    }

    [Theory]
    [InlineData("CallerFilePath", "string")]
    [InlineData("CallerMemberName", "string")]
    public async Task refuses_every_caller_information_attribute_on_a_hidden_add(string attribute, string type)
    {
        using var fixture = await CreateAsync(Override("Consumer.cs", Root
            + "\ninternal static class Probe { internal static object? Run() { Bag bag = [1]; return bag.Seen; } }\n" + Bag(attribute, type)));

        var plan = await PrepareAsync(fixture);

        await AssertRefusedAsync(fixture, plan, ["introduction.compiler-collection"], attribute);
    }

    [Theory]
    [InlineData("int[]")]
    [InlineData("System.ReadOnlySpan<int>")]
    public async Task prepares_collections_the_compiler_builds_beside_a_caller_information_add(string type)
    {
        using var fixture = await CreateAsync(Override("Consumer.cs", Root
            + "\ninternal static class Probe { internal static int Run() { " + type + " target = [1]; return target.Length; } }\n"
            + "internal static class Extensions { public static void Add(this " + type + " target, int item, " + CallerLine + ") { } }"));

        await AssertPreparedAsync(fixture, type);
    }

    [Fact]
    public async Task gives_each_refused_collection_its_own_blocker()
    {
        var source = Root + "\ninternal static class Probe\n{\n"
            + "    internal static object? One() { Bag bag = [1]; return bag.Seen; }\n"
            + "    internal static object? Two() { Bag bag = [2]; return bag.Seen; }\n}\n" + Bag("CallerLineNumber", "int");
        using var fixture = await CreateAsync(Override("Consumer.cs", source));

        var plan = await PrepareAsync(fixture);

        await AssertRefusedAsync(fixture, plan, ["introduction.compiler-collection"], "two collections");
        BlockedOffsets(plan, "introduction.compiler-collection").ShouldBe(
            [source.IndexOf("[1]", StringComparison.Ordinal), source.IndexOf("[2]", StringComparison.Ordinal)], ignoreOrder: true);
    }

    private static string Bag(string attribute, string type) => $$"""
        internal sealed class Bag : System.Collections.IEnumerable
        {
            internal object? Seen;
            public void Add(int item, [System.Runtime.CompilerServices.{{attribute}}] {{type}} value = default!) => Seen = value;
            public System.Collections.IEnumerator GetEnumerator() => System.Array.Empty<int>().GetEnumerator();
        }
        """;

    [Fact]
    public async Task anchors_changed_defaults_at_the_first_of_several()
    {
        var source = Root + "\ninternal static class Probe\n{\n    internal static int One() => Stamp();\n    internal static int Two() => Stamp();\n"
            + "    private static int Stamp(" + CallerLine + ") => line;\n}\n";
        using var fixture = await CreateAsync(Override("Consumer.cs", source));

        var plan = await PrepareAsync(fixture);

        await AssertRefusedAsync(fixture, plan, ["introduction.compiler-defaults"], "two moved defaults");
        BlockedOffsets(plan, "introduction.compiler-defaults").ShouldBe([source.IndexOf("Stamp()", StringComparison.Ordinal)]);
    }

    [Fact]
    public async Task anchors_a_removed_body_call_at_the_original_call()
    {
        using var fixture = await CreateAsync();
        var (closure, mapped) = await MappedAsync(fixture);
        var (document, root) = await OpenAsync(mapped, "Consumer.Forward.cs");
        var call = root.DescendantNodes().OfType<InvocationExpressionSyntax>().ShouldHaveSingleItem();
        var corrupted = mapped.WithDocumentSyntaxRoot(document.Id,
            root.ReplaceNode(call, SyntaxFactory.IdentifierName("path")));
        await StaticDependencyReuseFixture.AssertCompilesAsync(corrupted);

        var result = await closure.VerifyAsync(corrupted, CancellationToken.None);

        result.Blockers.Select(blocker => blocker.Code).ShouldBe(
            [$"introduction.compiler-arguments:{document.FilePath}:{Forward.IndexOf("System.IO.File.ReadAllText(path)", StringComparison.Ordinal)}"]);
    }

    [Fact]
    public async Task refuses_moved_generated_calls_in_property_initializers()
    {
        using var fixture = await CreateAsync(Override("Consumer.cs", Root + "\n" + """
            internal static class Probe
            {
                internal static System.Action Run { get; } = () =>
                {
                    using var resource = new Resource();
                };
            }
            """ + "\ninternal ref struct Resource { public void Dispose(" + CallerLine + ") { } }\n"));

        var plan = await PrepareAsync(fixture);

        await AssertRefusedAsync(fixture, plan, ["introduction.compiler-invocations"], "property initializer");
    }

    [Fact]
    public async Task refuses_a_generated_call_that_binds_to_a_different_method()
    {
        using var fixture = await CreateAsync(Override("Consumer.cs", "using Resource = Fixture.LeftResource;\n" + Root + "\n" + """
            internal static class Probe
            {
                internal static void Run()
                {
                    using var resource = new Resource();
                }
            }
            internal ref struct LeftResource { public void Dispose() { } }
            internal ref struct RightResource { public void Dispose() { } }
            """));
        var (closure, mapped) = await MappedAsync(fixture);
        var corrupted = await RebindAliasAsync(mapped, "Consumer.cs", "Resource", "Fixture.RightResource");

        var result = await closure.VerifyAsync(corrupted, CancellationToken.None);

        ShouldBlockWith(result.Blockers, ["introduction.compiler-invocations"], "the generated Dispose call has another target");
    }

    [Theory]
    [InlineData("unsealed class", "internal partial class Consumer")]
    [InlineData("public class", "public sealed partial class Consumer")]
    public async Task refuses_unsupported_class_modifiers(string name, string declaration)
    {
        string Change(string source) => source.Replace("internal sealed partial class Consumer", declaration, StringComparison.Ordinal);
        using var fixture = await CreateAsync(new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["Consumer.cs"] = Change(Root),
            ["Consumer.Forward.cs"] = Change(Forward),
            ["Consumer.Entry.cs"] = Change(Entry)
        });

        var plan = await PrepareAsync(fixture);

        await AssertRefusedAsync(fixture, plan, ["introduction.type-shape"], name);
    }

    [Theory]
    [InlineData("class attribute", "Consumer.cs", "attributes")]
    [InlineData("friend assembly", "Friend.cs", "InternalsVisibleTo")]
    public async Task refuses_class_attributes_and_friend_assemblies_with_an_accurate_reason(string name, string file, string reason)
    {
        var source = file == "Friend.cs" ? "[assembly: System.Runtime.CompilerServices.InternalsVisibleTo(\"Friend\")]"
            : Root.Replace("internal sealed partial class Consumer",
                "[System.Diagnostics.DebuggerDisplay(\"x\")] internal sealed partial class Consumer", StringComparison.Ordinal);
        using var fixture = await CreateAsync(Override(file, source));

        var plan = await PrepareAsync(fixture);

        await AssertRefusedAsync(fixture, plan, ["introduction.type-shape"], name);
        var blocker = plan.Sites.Where(site => site.Code == "introduction.type-shape").ShouldHaveSingleItem(name);
        blocker.Message.ShouldContain(reason);
        blocker.Message.ShouldNotContain("activation attributes", Case.Insensitive,
            "every class attribute refuses, not only those that activate the class");
    }

    [Fact]
    public async Task refuses_an_authored_interceptor_in_another_project()
    {
        const string interceptor = InterceptorAttribute
            + "namespace Peer { [System.Runtime.CompilerServices.InterceptsLocation(\"x\", 1, 1)] internal sealed class Marked { } }";
        using var fixture = await CreateAsync();
        using var workspace = StaticDependencyReuseFixture.CreateWorkspace(fixture.Root, fixture.Sources);
        var selected = workspace.CurrentSolution.Projects.Single();
        var peer = ProjectId.CreateNewId();
        var peerPath = fixture.PathFor("Peer.csproj");
        await File.WriteAllTextAsync(peerPath, "<Project />");
        await File.WriteAllTextAsync(fixture.PathFor("Peer.cs"), interceptor);
        workspace.AddProject(ProjectInfo.Create(peer, VersionStamp.Create(), "Peer", "Peer", LanguageNames.CSharp,
            filePath: peerPath, compilationOptions: selected.CompilationOptions, parseOptions: selected.ParseOptions,
            metadataReferences: selected.MetadataReferences));
        workspace.AddDocument(DocumentInfo.Create(DocumentId.CreateNewId(peer), "Peer.cs",
            loader: TextLoader.From(TextAndVersion.Create(SourceText.From(interceptor), VersionStamp.Create())),
            filePath: fixture.PathFor("Peer.cs")));
        var solution = workspace.CurrentSolution;
        await StaticDependencyReuseFixture.AssertCompilesAsync(solution);
        await ExplicitWorkspaceAcquisition.AttachAsync(solution, [selected.Name, "Peer"]);

        var plan = await new StaticDependencyIntroductionService().PrepareAsync(solution,
            fixture.Request with { ExpectedSourceFingerprint = await SolutionRevision.ComputeAsync(solution) });

        plan.Status.ShouldBe(StaticDependencyPlanStatus.Blocked);
        ShouldBlockWith(plan.Sites, ["introduction.interceptor"], "an interceptor anywhere in the solution can name a moved position");
        plan.Changes.HasChanges.ShouldBeFalse();
    }

    private static Dictionary<string, string> Override(string file, string source) =>
        new(StringComparer.Ordinal) { [file] = source };

    private static Task<StaticDependencyIntroductionPlan> PrepareAsync(StaticDependencyReuseFixture fixture) =>
        new StaticDependencyIntroductionService().PrepareAsync(fixture.Solution, fixture.Request);

    private static async Task AssertRefusedAsync(StaticDependencyReuseFixture fixture, StaticDependencyIntroductionPlan plan,
        string[] kinds, string because)
    {
        plan.Status.ShouldBe(StaticDependencyPlanStatus.Blocked, because);
        ShouldBlockWith(plan.Sites, kinds, because);
        plan.Sites.Select(site => site.Id).ShouldBeUnique(because);
        plan.Documents.ShouldBeEmpty(because);
        plan.Closure.ShouldBeEmpty(because);
        plan.Resolution.ShouldBeNull(because);
        plan.Changes.HasChanges.ShouldBeFalse(because);
        await fixture.AssertUntouchedAsync();
    }

    // Compiles the published text as a host would write it, not the planner's own tree.
    private static async Task AssertPreparedAsync(StaticDependencyReuseFixture fixture, string because)
    {
        var plan = await PrepareAsync(fixture);
        plan.Status.ShouldBe(StaticDependencyPlanStatus.Prepared,
            because + ": " + string.Join("; ", plan.Sites.Select(site => site.Code)));
        var published = fixture.Solution;
        foreach (var change in plan.Documents)
            published = published.WithDocumentText(StaticDependencyReuseFixture.Document(published, Path.GetFileName(change.Path)).Id,
                SourceText.From(change.After));
        await StaticDependencyReuseFixture.AssertCompilesAsync(published);
        await fixture.AssertUntouchedAsync();
    }

    private static int[] BlockedOffsets(StaticDependencyIntroductionPlan plan, string kind) => plan.Sites
        .Where(site => site.Code.StartsWith(kind + ":", StringComparison.Ordinal))
        .Select(site => int.Parse(site.Code[(site.Code.LastIndexOf(':') + 1)..], CultureInfo.InvariantCulture)).ToArray();

    private static async Task<(StaticDependencyIntroductionClosure Closure, Solution Mapped)> MappedAsync(
        StaticDependencyReuseFixture fixture)
    {
        var plan = await PrepareAsync(fixture);
        plan.Status.ShouldBe(StaticDependencyPlanStatus.Prepared, string.Join("; ", plan.Sites.Select(site => site.Code)));
        return await MappedClosureAsync(fixture, plan.Changes.ChangedSolution.ShouldNotBeNull());
    }

    private static async Task<(Document Document, SyntaxNode Root)> OpenAsync(Solution solution, string file)
    {
        var document = StaticDependencyReuseFixture.Document(solution, file);
        return (document, (await document.GetSyntaxRootAsync()).ShouldNotBeNull());
    }

    private static async Task<Solution> RebindAliasAsync(Solution solution, string file, string alias, string target)
    {
        var (document, root) = await OpenAsync(solution, file);
        var directive = root.DescendantNodes().OfType<UsingDirectiveSyntax>()
            .Single(item => item.Alias?.Name.Identifier.ValueText == alias);
        var name = directive.Name.ShouldNotBeNull();
        var rebound = solution.WithDocumentSyntaxRoot(document.Id, root.ReplaceNode(name,
            SyntaxFactory.ParseName(target).WithTriviaFrom(name)));
        await StaticDependencyReuseFixture.AssertCompilesAsync(rebound);
        return rebound;
    }
}
