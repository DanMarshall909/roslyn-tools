using System.Globalization;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;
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
        (await RunProbeAsync(lower)).ShouldBe((int)(await RunProbeAsync(fixture.Solution))! + 1, name);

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

        var published = await AssertPreparedAsync(fixture, name);

        (await RunProbeAsync(published)).ShouldBe(await RunProbeAsync(fixture.Solution), name);
    }

    private static string HiddenCallProbe(string expression, string members) =>
        "internal static class Probe\n{\n    internal static int Run() => " + expression + ";\n}\n"
        + "internal sealed class Items\n{\n    " + members + "\n}\n";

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
    // A late-bound member binds at run time to whatever its receiver holds, here a Type.
    [InlineData("assembly reached through a dynamic type",
        "internal static object Go() { dynamic type = typeof(Scanner); return type.Assembly.CreateInstance(\"Fixture.Consumer\"); }", "Assembly.CreateInstance")]
    [InlineData("type reached through dynamic GetType",
        "internal static object Go(object value) => ((dynamic)value).GetType().Assembly;", "Assembly;")]
    [InlineData("assembly reached through a conditional dynamic access",
        "internal static object? Go(object value) => ((dynamic)value)?.Assembly;", "Assembly;")]
    [InlineData("method reached through a dynamic delegate",
        "internal static object Go(System.Func<int> make) => ((dynamic)make).Method;", "Method;")]
    // Expression trees and the runtime binder bind members by name when the tree or call site runs.
    [InlineData("expression property bound by name",
        "internal static object Go() => System.Linq.Expressions.Expression.Property(System.Linq.Expressions.Expression.Constant(typeof(Scanner)), \"Assembly\");", "Property(")]
    [InlineData("expression call bound by name",
        "internal static object Go(System.Linq.Expressions.Expression assembly) => System.Linq.Expressions.Expression.Call(assembly, \"CreateInstance\", null, System.Linq.Expressions.Expression.Constant(\"Fixture.Consumer\"));", "Call(")]
    [InlineData("expression field bound by name",
        "internal static object Go(System.Linq.Expressions.Expression value) => System.Linq.Expressions.Expression.Field(value, \"Value\");", "Field(")]
    [InlineData("expression member bound by name",
        "internal static object Go(System.Linq.Expressions.Expression type) => System.Linq.Expressions.Expression.PropertyOrField(type, \"Assembly\");", "PropertyOrField(")]
    [InlineData("runtime binder constructing a call site",
        "internal static object Go() => Microsoft.CSharp.RuntimeBinder.Binder.InvokeConstructor(Microsoft.CSharp.RuntimeBinder.CSharpBinderFlags.None, typeof(Scanner), null);", "InvokeConstructor(")]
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
    [InlineData("late-bound member that no reflection member carries", ScannerHead
        + "    internal static object Go(object value) => ((dynamic)value).Replace(\"a\", \"b\");\n}")]
    [InlineData("late-bound type name", ScannerHead
        + "    internal static object Go(object value) => ((dynamic)value).GetType().Name;\n}")]
    [InlineData("expression parameter named by a string", ScannerHead
        + "    internal static object Go() => System.Linq.Expressions.Expression.Parameter(typeof(int), \"value\");\n}")]
    public async Task prepares_reflection_that_cannot_reach_a_constructor(string name, string source)
    {
        using var fixture = await CreateAsync(Override("Other.cs", source), dynamicBinder: true);

        await AssertPreparedAsync(fixture, name);
    }

    // A block whose only statement is wide is stored differently by the parser and by a rewritten tree,
    // although both print the same text. Read calls each added method, so the run reaches it.
    [Theory]
    [InlineData("method", "Consumer.Entry.cs", "    internal string Read(string path) => _initial + _code + path;",
        "    internal string Load(string name)\n    {\n        return System.IO.File.ReadAllText(System.IO.Path.Combine(System.IO.Path.GetDirectoryName(name)!, \"settings.json\"));\n    }\n"
        + "    internal string Read(string path) => _initial + _code + path + Load(path);")]
    [InlineData("try statement", "Consumer.Entry.cs", "    internal string Read(string path) => _initial + _code + path;",
        "    internal string Safe(string path)\n    {\n        try { return System.IO.File.ReadAllText(path); } catch (System.IO.IOException) { return \"\"; }\n    }\n"
        + "    internal string Read(string path) => _initial + _code + path + Safe(path);")]
    [InlineData("conditional return", "Consumer.Entry.cs", "    internal string Read(string path) => _initial + _code + path;",
        "    internal string Maybe(string path)\n    {\n        return path.Length == 0 ? \"\" : System.IO.File.ReadAllText(path);\n    }\n"
        + "    internal string Read(string path) => _initial + _code + path + Maybe(path);")]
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

        // CoreCLR implements the vararg calling convention only on Windows, so only there can it run.
        await AssertPreparedAsync(fixture, arguments, run: OperatingSystem.IsWindows());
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

        var published = await AssertPreparedAsync(fixture, type);

        (await RunProbeAsync(published)).ShouldBe(await RunProbeAsync(fixture.Solution), type);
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

    // The compiler drops a call to a [Conditional] method whose symbol is undefined, or to a partial
    // method without an implementation, together with its arguments. An instance call would run both.
    [Theory]
    [InlineData("conditional method", "Log.Note", "M:Fixture.Log.Note(System.String)")]
    [InlineData("partial method without an implementation", "Note", "M:Fixture.Consumer.Note(System.String)")]
    public async Task refuses_source_calls_the_compiler_omits(string name, string call, string sourceId)
    {
        const string contracts = """
            namespace Fixture;
            internal interface IReader
            {
                string ReadAllText(string path);
                void Note(string text);
            }
            internal sealed class BclReader : IReader
            {
                public string ReadAllText(string path) => System.IO.File.ReadAllText(path);
                public void Note(string text) { }
            }
            internal static class Log
            {
                [System.Diagnostics.Conditional("NEVER")]
                internal static void Note(string text) { }
            }
            """;
        var entry = Entry.Replace("    internal string Read(string path) => _initial + _code + path;",
            "    static partial void Note(string text);\n"
            + "    internal string Read(string path)\n    {\n        " + call + "(path);\n        return _initial + _code + path;\n    }",
            StringComparison.Ordinal);
        entry.ShouldNotBe(Entry, name);
        using var fixture = await CreateAsync(new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["Contracts.cs"] = contracts,
            ["Consumer.Entry.cs"] = entry
        }, sourceId: sourceId, targetId: "M:Fixture.IReader.Note(System.String)");
        // The refusal is only justified if the compiler really drops the call and its argument.
        var witness = fixture.Solution.AddDocument(DocumentId.CreateNewId(fixture.Solution.ProjectIds.Single()), "Witness.cs",
            SourceText.From("namespace Fixture;\ninternal static class Probe { internal static int Run() => Consumer.Witness(); }\n"
                + "internal sealed partial class Consumer\n{\n    private static int s_evaluated;\n"
                + "    internal static int Witness() { " + call + "(Evaluate()); return s_evaluated; }\n"
                + "    private static string Evaluate() { s_evaluated++; return \"evaluated\"; }\n}\n"));
        (await RunProbeAsync(witness)).ShouldBe(0, name);

        var plan = await PrepareAsync(fixture);

        await AssertRefusedAsync(fixture, plan, ["introduction.mapping"], name);
        plan.Sites.ShouldContain(site => site.Code == "introduction.mapping"
            && site.Message.Contains("omit", StringComparison.Ordinal), name);
    }

    // Text in an inactive #if branch is not compiled here, so the planner cannot see what another
    // configuration does with the lines the introduction moves or the constructors it changes.
    [Fact]
    public async Task refuses_caller_information_in_an_inactive_branch_of_a_consumer_document()
    {
        var source = Root + "\ninternal static class Probe\n{\n    internal static int Run()\n    {\n"
            + "#if OTHER\n        return Line();\n#else\n        return 0;\n#endif\n    }\n"
            + "    private static int Line(" + CallerLine + ") => line;\n}\n";
        using var fixture = await CreateAsync(Override("Consumer.cs", source));
        // The other configuration runs the inactive call, whose line the inserted field would move.
        var other = WithSymbols(fixture.Solution, "OTHER");
        var lower = other.WithDocumentText(StaticDependencyReuseFixture.Document(other, "Consumer.cs").Id,
            SourceText.From("\n" + source));
        (await RunProbeAsync(lower)).ShouldBe((int)(await RunProbeAsync(other))! + 1);

        var plan = await PrepareAsync(fixture);

        await AssertRefusedAsync(fixture, plan, ["introduction.conditional-compilation"], "inactive caller information");
        plan.Sites.ShouldContain(site => site.Code == "introduction.conditional-compilation:"
            + $"{fixture.PathFor("Consumer.cs")}:{source.IndexOf("        return Line();", StringComparison.Ordinal)}");
    }

    // The other configuration creates the consumer through a constructor the introduction changes.
    [Theory]
    [InlineData("creation", "", "new Consumer(path: \"other\")")]
    [InlineData("activation by name", "",
        "System.Activator.CreateInstance(System.Type.GetType(\"Fixture.Consumer\", true)!, \"other\")!")]
    public async Task refuses_an_inactive_branch_that_names_the_consumer_in_an_unchanged_document(
        string name, string usings, string make)
    {
        var elsewhere = usings + "namespace Fixture;\ninternal static class Elsewhere\n{\n#if OTHER\n"
            + "    internal static object Make() => " + make + ";\n#endif\n}\n";
        using var fixture = await CreateAsync(Override("Elsewhere.cs", elsewhere));
        var other = WithSymbols(fixture.Solution, "OTHER");
        await StaticDependencyReuseFixture.AssertCompilesAsync(other);
        var (document, root) = await OpenAsync(other, "Elsewhere.cs");
        var model = (await document.GetSemanticModelAsync()).ShouldNotBeNull();
        var reached = model.GetOperation(root.DescendantNodes().OfType<ArrowExpressionClauseSyntax>().Single().Expression);
        (reached is IObjectCreationOperation { Constructor.ContainingType.Name: "Consumer" }
            || make.Contains("Activator", StringComparison.Ordinal)).ShouldBeTrue(name);

        var plan = await PrepareAsync(fixture);

        await AssertRefusedAsync(fixture, plan, ["introduction.conditional-compilation"], name);
        plan.Sites.ShouldContain(site => site.Code == "introduction.conditional-compilation:"
            + $"{fixture.PathFor("Elsewhere.cs")}:{elsewhere.IndexOf("    internal static object Make", StringComparison.Ordinal)}", name);
    }

    [Fact]
    public async Task refuses_a_changed_document_that_compiles_differently_in_another_configuration()
    {
        var callers = Callers.Replace("        var consumer = new Consumer(path: path);",
            "#if OTHER\n        _ = path.Length;\n#endif\n        var consumer = new Consumer(path: path);", StringComparison.Ordinal);
        callers.ShouldNotBe(Callers);
        using var fixture = await CreateAsync(Override("Callers.cs", callers));

        var plan = await PrepareAsync(fixture);

        await AssertRefusedAsync(fixture, plan, ["introduction.conditional-compilation"], "a changed document with #if");
        plan.Sites.ShouldContain(site => site.Code == "introduction.conditional-compilation:"
            + $"{fixture.PathFor("Callers.cs")}:{callers.IndexOf("#if OTHER", StringComparison.Ordinal)}");
    }

    [Fact]
    public async Task prepares_an_inactive_branch_in_an_unchanged_document_that_does_not_name_the_consumer()
    {
        using var fixture = await CreateAsync(Override("Other.cs",
            "namespace Fixture;\ninternal static class Unrelated\n{\n#if OTHER\n    internal static string Value => \"other\";\n#endif\n}\n"));

        await AssertPreparedAsync(fixture, "an unrelated inactive branch");
    }

    private static Solution WithSymbols(Solution solution, params string[] symbols)
    {
        var project = solution.Projects.Single();
        return solution.WithProjectParseOptions(project.Id,
            ((CSharpParseOptions)project.ParseOptions.ShouldNotBeNull()).WithPreprocessorSymbols(symbols));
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

    // Compiles and runs the published text as a host would write it, not the planner's own tree.
    private static async Task<Solution> AssertPreparedAsync(StaticDependencyReuseFixture fixture, string because, bool run = true)
    {
        var plan = await PrepareAsync(fixture);
        plan.Status.ShouldBe(StaticDependencyPlanStatus.Prepared,
            because + ": " + string.Join("; ", plan.Sites.Select(site => site.Code)));
        var published = Published(fixture.Solution, plan);
        await StaticDependencyReuseFixture.AssertCompilesAsync(published);
        if (run)
            await AssertSameRunAsync(fixture.Solution, published, because);
        await fixture.AssertUntouchedAsync();
        return published;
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
