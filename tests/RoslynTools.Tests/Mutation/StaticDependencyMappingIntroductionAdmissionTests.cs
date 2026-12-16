using System.Globalization;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;
using RoslynTools.Core;
using RoslynTools.Services;
using RoslynTools.Tests.Infrastructure;
using Shouldly;
using static RoslynTools.Tests.Mutation.StaticDependencyMappingIntroductionConstructorChainTests;
using static RoslynTools.Tests.Mutation.StaticDependencyRuntimeComparison;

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
        "internal static object Go() { dynamic type = typeof(Scanner); return type.Assembly.CreateInstance(\"Fixture.Consumer\"); }", "Assembly.CreateInstance",
        "Scanner.Go()", "activation")]
    [InlineData("type reached through dynamic GetType",
        "internal static object Go(object value) => ((dynamic)value).GetType().Assembly;", "Assembly;",
        "Scanner.Go(new object())", "assembly")]
    [InlineData("assembly reached through a conditional dynamic access",
        "internal static object? Go(object value) => ((dynamic)value)?.Assembly;", "Assembly;",
        "Scanner.Go(typeof(RunProbe))", "assembly")]
    [InlineData("method reached through a dynamic delegate",
        "internal static object Go(System.Func<int> make) => ((dynamic)make).Method;", "Method;",
        "Scanner.Go(() => 1)", "method")]
    // Expression trees and the runtime binder bind members by name when the tree or call site runs.
    [InlineData("expression property bound by name",
        "internal static object Go() => System.Linq.Expressions.Expression.Property(System.Linq.Expressions.Expression.Constant(typeof(Scanner)), \"Assembly\");", "Property(",
        "Value(Scanner.Go())", "assembly")]
    [InlineData("expression call bound by name",
        "internal static object Go(System.Linq.Expressions.Expression assembly) => System.Linq.Expressions.Expression.Call(assembly, \"CreateInstance\", null, System.Linq.Expressions.Expression.Constant(\"Fixture.Consumer\"));", "Call(",
        "Value(Scanner.Go(System.Linq.Expressions.Expression.Constant(typeof(RunProbe).Assembly)))", "activation")]
    [InlineData("expression field bound by name",
        "internal static object Go(System.Linq.Expressions.Expression value) => System.Linq.Expressions.Expression.Field(value, \"Value\");", "Field(",
        "Value(Scanner.Go(System.Linq.Expressions.Expression.Constant(new System.Runtime.CompilerServices.StrongBox<System.Type>(typeof(RunProbe)))))", "type")]
    [InlineData("expression member bound by name",
        "internal static object Go(System.Linq.Expressions.Expression type) => System.Linq.Expressions.Expression.PropertyOrField(type, \"Assembly\");", "PropertyOrField(",
        "Value(Scanner.Go(System.Linq.Expressions.Expression.Constant(typeof(RunProbe))))", "assembly")]
    [InlineData("runtime binder constructing a call site",
        "internal static System.Runtime.CompilerServices.CallSiteBinder Go(Microsoft.CSharp.RuntimeBinder.CSharpArgumentInfo[] arguments) => Microsoft.CSharp.RuntimeBinder.Binder.InvokeConstructor(Microsoft.CSharp.RuntimeBinder.CSharpBinderFlags.None, typeof(Scanner), arguments);", "InvokeConstructor(",
        "Constructed(Scanner.Go(new[] { Microsoft.CSharp.RuntimeBinder.CSharpArgumentInfo.Create(Microsoft.CSharp.RuntimeBinder.CSharpArgumentInfoFlags.IsStaticType | Microsoft.CSharp.RuntimeBinder.CSharpArgumentInfoFlags.UseCompileTimeType, null), Microsoft.CSharp.RuntimeBinder.CSharpArgumentInfo.Create(Microsoft.CSharp.RuntimeBinder.CSharpArgumentInfoFlags.UseCompileTimeType, null) }))", "consumer")]
    public async Task refuses_source_visible_runtime_activation(string name, string member, string anchor,
        string? reach = null, string? reached = null)
    {
        var source = ScannerHead + "    " + member + "\n}\n";
        using var fixture = await CreateAsync(Override("Scanner.cs", source), dynamicBinder: true);
        // No symbol shows what a late-bound name reaches, so those rows run it.
        if (reach is not null)
            (await OutcomeAsync(fixture.Solution, ReachProbe.Replace("%REACH%", reach, StringComparison.Ordinal))).ShouldBe(reached, name);

        var plan = await PrepareAsync(fixture);

        await AssertRefusedAsync(fixture, plan, ["introduction.reflection"], name);
        plan.Sites.ShouldContain(site => site.Code ==
            $"introduction.reflection:{fixture.PathFor("Scanner.cs")}:{source.IndexOf(anchor, StringComparison.Ordinal)}", name);
    }

    // Names what an expression reaches at run time. Activation by name fails here only because the
    // consumer's constructors are not public; it has then already looked for one.
    private const string ReachProbe = """
        namespace Fixture;
        internal static class RunProbe
        {
            internal static string Run()
            {
                try
                {
                    return %REACH% switch
                    {
                        System.Reflection.Assembly => "assembly",
                        System.Type => "type",
                        System.Reflection.MethodInfo => "method",
                        Consumer => "consumer",
                        var other => "unexpected: " + other
                    };
                }
                catch (System.Exception error) when (error.GetBaseException() is System.MissingMethodException)
                {
                    return "activation";
                }
            }
            private static object? Value(object expression) => System.Linq.Expressions.Expression.Lambda(
                (System.Linq.Expressions.Expression)expression).Compile().DynamicInvoke();
            private static object? Constructed(System.Runtime.CompilerServices.CallSiteBinder binder)
            {
                var site = System.Runtime.CompilerServices.CallSite<System.Func<System.Runtime.CompilerServices.CallSite,
                    System.Type, string, object>>.Create(binder);
                return site.Target(site, typeof(Consumer), System.IO.Path.Combine(@"%DATA%", "data"));
            }
        }
        """;

    // The names a late-bound call can reach come from the types of the project that makes it. Only the
    // peer project has Plugin, which holds an assembly.
    [Theory]
    [InlineData("((dynamic)value).Assembly", "Assembly", true)]
    [InlineData("((dynamic)value).Plugin", "Plugin", true)]
    [InlineData("((dynamic)value).Replace(\"a\", \"b\")", "Replace", false)]
    public async Task judges_late_bound_calls_in_every_project(string call, string member, bool refused)
    {
        string Scanner(string space, string body) => "namespace " + space
            + ";\ninternal static class Scanner { internal static object Go(object value) => " + body + "; }\n";
        var peer = Scanner("Peer", call) + "public sealed class Holder { public System.Reflection.Assembly? Plugin { get; set; } }\n";
        using var fixture = await CreateAsync(Override("Other.cs", Scanner("Fixture", "((dynamic)value).Trim()")), dynamicBinder: true);

        var plan = await PrepareWithPeerAsync(fixture, peer);

        plan.Status.ShouldBe(refused ? StaticDependencyPlanStatus.Blocked : StaticDependencyPlanStatus.Prepared,
            string.Join("; ", plan.Sites.Select(site => site.Code)));
        ShouldBlockWith(plan.Sites, refused ? ["introduction.reflection"] : [], call);
        if (refused)
            plan.Sites.ShouldContain(site => site.Code ==
                $"introduction.reflection:{fixture.PathFor("Peer.cs")}:{peer.IndexOf(member, StringComparison.Ordinal)}");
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

    // Keeps what a variable argument list carried, so a run can compare it. The field has no initializer,
    // because that would add a static constructor, which the introduction refuses.
    internal const string RecordingVariable =
        "    private static string? s_packed;\n    internal string? Packed() => s_packed;\n    private static void Variable(__arglist)\n    {\n"
            + "        var items = new System.ArgIterator(__arglist);\n        while (items.GetRemainingCount() > 0)\n"
            + "            s_packed += System.TypedReference.ToObject(items.GetNextArg()) + \";\";\n    }\n";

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
            .Replace("    internal Consumer(bool flag)", RecordingVariable + "    internal Consumer(bool flag)", StringComparison.Ordinal);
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

        var plan = await PrepareWithPeerAsync(fixture, interceptor);

        plan.Status.ShouldBe(StaticDependencyPlanStatus.Blocked);
        ShouldBlockWith(plan.Sites, ["introduction.interceptor"], "an interceptor anywhere in the solution can name a moved position");
        plan.Changes.HasChanges.ShouldBeFalse();
    }

    // Plans with a second project, which the selected one references on request.
    internal static async Task<StaticDependencyIntroductionPlan> PrepareWithPeerAsync(StaticDependencyReuseFixture fixture, string source,
        bool referenced = false, Func<Solution, Task>? premise = null)
    {
        using var workspace = StaticDependencyReuseFixture.CreateWorkspace(fixture.Root, fixture.Sources);
        workspace.TryApplyChanges(workspace.CurrentSolution.WithProjectMetadataReferences(workspace.CurrentSolution.ProjectIds.Single(),
            fixture.Solution.Projects.Single().MetadataReferences)).ShouldBeTrue();
        var selected = workspace.CurrentSolution.Projects.Single();
        var peer = ProjectId.CreateNewId();
        var peerPath = fixture.PathFor("Peer.csproj");
        await File.WriteAllTextAsync(peerPath, "<Project />");
        await File.WriteAllTextAsync(fixture.PathFor("Peer.cs"), source);
        workspace.AddProject(ProjectInfo.Create(peer, VersionStamp.Create(), "Peer", "Peer", LanguageNames.CSharp,
            filePath: peerPath, compilationOptions: selected.CompilationOptions, parseOptions: selected.ParseOptions,
            metadataReferences: selected.MetadataReferences));
        workspace.AddDocument(DocumentInfo.Create(DocumentId.CreateNewId(peer), "Peer.cs",
            loader: TextLoader.From(TextAndVersion.Create(SourceText.From(source), VersionStamp.Create())),
            filePath: fixture.PathFor("Peer.cs")));
        if (referenced)
            workspace.TryApplyChanges(workspace.CurrentSolution.AddProjectReference(selected.Id, new ProjectReference(peer))).ShouldBeTrue();
        var solution = workspace.CurrentSolution;
        if (premise is not null)
            await premise(solution);
        await StaticDependencyReuseFixture.AssertCompilesAsync(solution);
        await ExplicitWorkspaceAcquisition.AttachAsync(solution, [selected.Name, "Peer"]);

        return await new StaticDependencyIntroductionService().PrepareAsync(solution,
            fixture.Request with { ExpectedSourceFingerprint = await SolutionRevision.ComputeAsync(solution) });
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

    // ADR-0107 lists these as safe programs that introduction refuses, with the codes they get.
    [Theory]
    [InlineData("explicitly typed local", "Callers.cs", "introduction.caller-binding introduction.consumer introduction.type-use")]
    [InlineData("documentation comment", "Other.cs", "introduction.type-use")]
    [InlineData("symbol document", "Other.cs", "introduction.reflection")]
    public async Task refuses_documented_safe_programs(string name, string file, string kinds)
    {
        var source = name switch
        {
            "explicitly typed local" => Callers.Replace("var consumer = new Consumer(path: path)",
                "Consumer consumer = new Consumer(path: path)", StringComparison.Ordinal),
            "documentation comment" => "namespace Fixture;\n/// <summary><see cref=\"Consumer\"/></summary>\ninternal static class Other { }\n",
            _ => ScannerHead + "    internal static object Go() => System.Linq.Expressions.Expression.SymbolDocument(\"a\");\n}\n"
        };
        source.ShouldNotBe(Callers);
        using var fixture = await CreateAsync(Override(file, source), dynamicBinder: true);

        await AssertRefusedAsync(fixture, await PrepareAsync(fixture), kinds.Split(' '), name);
    }

    // The same creation without a selected call in its arguments is admitted.
    [Theory]
    [InlineData("path", false)]
    [InlineData("System.IO.File.ReadAllText(path)", true)]
    public async Task refuses_a_selected_call_that_is_an_argument_of_a_consumer_creation(string argument, bool refused)
    {
        var entry = Entry.Replace("    internal string Read(", "    internal string Copy(IReader input, string path)\n    {\n"
            + "        var consumer = new Consumer(" + argument + ");\n        return consumer.Read(path);\n    }\n    internal string Read(",
            StringComparison.Ordinal);
        using var created = await CreateAsync(Override("Consumer.Entry.cs", entry));
        var fixture = created with
        {
            Request = created.Request with
            {
                Callers = [.. created.Request.Callers, created.Request.Callers[0] with
                {
                    MethodDocumentationId = "M:Fixture.Consumer.Copy(Fixture.IReader,System.String)",
                    ParameterOrdinal = 0
                }]
            }
        };

        if (!refused)
        {
            await AssertPreparedAsync(fixture, argument);
            return;
        }
        var plan = await PrepareAsync(fixture);
        await AssertRefusedAsync(fixture, plan, ["introduction.caller-binding"], argument);
        // A blocked selected call reports where it is; any other blocker reports the project.
        plan.Sites.Where(site => site.Code == "introduction.atomic-refusal").Select(site => (site.Path, site.SpanStart))
            .ShouldContain((fixture.PathFor("Consumer.Entry.cs"), entry.IndexOf("System.IO.File", StringComparison.Ordinal)));
        var located = plan.Sites.Single(site => site.Code.StartsWith("introduction.caller-binding", StringComparison.Ordinal));
        (located.Path, located.SpanStart).ShouldBe((fixture.PathFor(StaticDependencyReuseFixture.ProjectName + ".csproj"), 0));
        located.Code.ShouldEndWith($":{fixture.PathFor("Consumer.Entry.cs")}:{entry.IndexOf("new Consumer(", StringComparison.Ordinal)}");
    }

    [Fact]
    public async Task prepares_a_caller_of_an_override_that_the_consumer_declares()
    {
        using var fixture = await CreateAsync(new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["Consumer.Entry.cs"] = Entry.Replace("    internal string Read(",
                "    public override string ToString() => _initial;\n    internal string Read(", StringComparison.Ordinal),
            ["Callers.cs"] = Callers.Replace("return consumer.Read(\"zero\")", "return consumer.ToString()", StringComparison.Ordinal)
        });

        await AssertPreparedAsync(fixture, "override the consumer declares");
    }

    // A partial method that has an implementation is an ordinary call, which the compiler keeps.
    [Fact]
    public async Task prepares_a_partial_source_method_that_has_an_implementation()
    {
        const string reader = "    public string ReadAllText(string path) => System.IO.File.ReadAllText(path);\n";
        var contracts = StaticDependencyReuseFixture.Contracts
            .Replace("    string ReadAllText(string path);", "    string ReadAllText(string path);\n    void Note(string text);", StringComparison.Ordinal)
            + "\ninternal static class Log { internal static string Seen = \"\"; }\n";
        contracts.ShouldContain(reader.Trim());
        contracts = contracts.Replace(reader.Trim(), reader.Trim() + "\n    public void Note(string text) => Log.Seen += text;", StringComparison.Ordinal);
        var entry = Entry.Replace("    internal string Read(string path) => _initial + _code + path;",
            "    static partial void Note(string text);\n    static partial void Note(string text) => Log.Seen += text;\n"
            + "    internal string Read(string path) { Note(\"noted\"); return _initial + _code + Log.Seen; }", StringComparison.Ordinal);
        using var fixture = await CreateAsync(new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["Contracts.cs"] = contracts,
            ["Consumer.Entry.cs"] = entry
        }, sourceId: "M:Fixture.Consumer.Note(System.String)", targetId: "M:Fixture.IReader.Note(System.String)");

        // The recording reader stands in for another method, so this compares the bound callers only.
        var published = await AssertPreparedAsync(fixture, "implemented partial method", run: false);

        (await OpenAsync(published, "Consumer.Entry.cs")).Root.ToString().ShouldContain("this._reader.Note(\"noted\")");
        (await OutcomeAsync(fixture.Solution, CallersProbe)).ShouldBe("R3noted|R7notednoted");
        (await OutcomeAsync(published, CallersProbe)).ShouldBe("R3noted|R7notednoted");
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
            + $"{fixture.PathFor("Consumer.cs")}:{source.IndexOf("#if OTHER", StringComparison.Ordinal)}");
    }

    // The other configuration creates the consumer through a constructor the introduction changes.
    [Theory]
    [InlineData("creation", "new Consumer(path: path)")]
    [InlineData("name in a string", "\"Fixture.Consumer\"")]
    [InlineData("name in a verbatim string", "@\"Fixture.Consumer\"")]
    [InlineData("name in a raw string", "\"\"\"Fixture.Consumer\"\"\"")]
    [InlineData("name in an interpolated string", "$\"Fixture.Consumer{\"\"}\"")]
    [InlineData("name in a UTF-8 string", "System.Text.Encoding.UTF8.GetString(\"Fixture.Consumer\"u8)")]
    [InlineData("name spelled with an escape", "\"Fixture.\\u0043onsumer\"")]
    public async Task refuses_an_inactive_branch_that_names_the_consumer_in_an_unchanged_document(string name, string make)
    {
        // Activation finds the constructor that takes one string, which the introduction gives a reader.
        if (!make.StartsWith("new", StringComparison.Ordinal))
            make = "System.Activator.CreateInstance(System.Type.GetType(" + make + ", true)!, System.Reflection.BindingFlags.Instance"
                + " | System.Reflection.BindingFlags.NonPublic, null, new object[] { path }, null)!";
        var elsewhere = "namespace Fixture;\ninternal static class Elsewhere\n{\n#if OTHER\n"
            + "    internal static object Make(string path) => " + make + ";\n#endif\n}\n";
        const string probe = "namespace Fixture;\ninternal static class RunProbe\n{\n    internal static string Run()\n    {\n"
            + "        try { return Elsewhere.Make(System.IO.Path.Combine(@\"%DATA%\", \"data\")).GetType().Name; }\n"
            + "        catch (System.MissingMethodException) { return \"no such constructor\"; }\n    }\n}\n";
        using var introduced = await CreateAsync();
        var converted = await AssertPreparedAsync(introduced, name);
        (await OutcomeAsync(converted.AddDocument(DocumentId.CreateNewId(converted.ProjectIds.Single()), "Elsewhere.cs",
            SourceText.From(elsewhere)), probe, "OTHER")).ShouldBe(name == "creation" ? DoesNotCompile + "CS1729" : "no such constructor", name);
        using var fixture = await CreateAsync(Override("Elsewhere.cs", elsewhere));
        (await OutcomeAsync(fixture.Solution, probe, "OTHER")).ShouldBe("Consumer", name);

        var plan = await PrepareAsync(fixture);

        await AssertRefusedAsync(fixture, plan, ["introduction.conditional-compilation"], name);
        plan.Sites.ShouldContain(site => site.Code == "introduction.conditional-compilation:"
            + $"{fixture.PathFor("Elsewhere.cs")}:{elsewhere.IndexOf("    internal static object Make", StringComparison.Ordinal)}", name);
    }

    [Fact]
    public async Task refuses_a_changed_document_that_compiles_differently_in_another_configuration()
    {
        // The edit passes the caller's parameter, which another configuration here renames.
        const string parameter = "internal static string First(int code, IReader input, string path)";
        const string conditional = "internal static string First(int code,\n#if OTHER\n        IReader other,\n#else\n        IReader input,\n#endif\n        string path)";
        var callers = Callers.Replace(parameter, conditional, StringComparison.Ordinal);
        callers.ShouldNotBe(Callers);
        using var introduced = await CreateAsync();
        var converted = await AssertPreparedAsync(introduced, "callers without a directive");
        var (document, root) = await OpenAsync(converted, "Callers.cs");
        (await OutcomeAsync(converted.WithDocumentText(document.Id, SourceText.From(root.ToFullString()
            .Replace(parameter, conditional, StringComparison.Ordinal))), CallersProbe, "OTHER")).ShouldBe(DoesNotCompile + "CS0103");
        using var fixture = await CreateAsync(Override("Callers.cs", callers));
        (await OutcomeAsync(fixture.Solution, CallersProbe, "OTHER")).ShouldNotStartWith(DoesNotCompile);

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

    internal static Solution WithSymbols(Solution solution, params string[] symbols)
    {
        var project = solution.Projects.Single();
        return solution.WithProjectParseOptions(project.Id,
            ((CSharpParseOptions)project.ParseOptions.ShouldNotBeNull()).WithPreprocessorSymbols(symbols));
    }

    internal static Dictionary<string, string> Override(string file, string source) =>
        new(StringComparer.Ordinal) { [file] = source };

    internal static Task<StaticDependencyIntroductionPlan> PrepareAsync(StaticDependencyReuseFixture fixture) =>
        new StaticDependencyIntroductionService().PrepareAsync(fixture.Solution, fixture.Request);

    internal static async Task AssertRefusedAsync(StaticDependencyReuseFixture fixture, StaticDependencyIntroductionPlan plan,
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
    internal static async Task<Solution> AssertPreparedAsync(StaticDependencyReuseFixture fixture, string because, bool run = true)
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
