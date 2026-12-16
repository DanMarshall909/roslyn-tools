using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;
using RoslynTools.Core;
using RoslynTools.Services;
using RoslynTools.Tests.Infrastructure;
using Shouldly;
using static RoslynTools.Tests.Mutation.StaticDependencyMappingIntroductionAdmissionTests;
using static RoslynTools.Tests.Mutation.StaticDependencyMappingIntroductionConstructorChainTests;
using static RoslynTools.Tests.Mutation.StaticDependencyRuntimeComparison;

namespace RoslynTools.Tests.Mutation;

// What introduction, existing-field reuse and the mapping service all refuse because one compiled
// configuration cannot show it: other preprocessor symbols, calls the compiler omits, and values it
// derives from source text. Each refusal first runs the conversion it prevents and shows the change.
public sealed class StaticDependencyMappingConfigurationTests
{
    private const string FileAliasLine = "using FileAlias = System.IO.File;\n";
    private const string NoteId = "M:Fixture.Log.Note(System.String)";
    private const string NoteTargetId = "M:Fixture.IReader.Note(System.String)";
    private const string StaticCall = "System.IO.File.ReadAllText(";
    private const string Log = "namespace Fixture;\ninternal static class Log\n{\n    internal static string Seen = \"\";\n"
        + "    internal static void Note(string text) => Seen += text;\n}\n";

    private const string ReuseProbe = """
        namespace Fixture;
        internal static class RunProbe
        {
            internal static string Run() => Callers.First(new BclReader(), System.IO.Path.Combine(@"%DATA%", "data"));
        }
        """;

    private static readonly string NoteEntry = Entry.Replace("internal string Read(string path) => _initial + _code + path;",
        "internal string Read(string path) { Log.Note(\"x\"); return _initial + _code + Log.Seen; }", StringComparison.Ordinal);

    // The compiler drops a call to a conditional method, so the converted program loses the effect.
    [Theory]
    [InlineData("conditional method", "internal class IReader",
        "[System.Diagnostics.Conditional(\"NEVER\")] internal void Note(string text) => Log.Note(text);",
        "internal void Note(string text) => Log.Note(text);")]
    [InlineData("override of a conditional method",
        "internal class Base { [System.Diagnostics.Conditional(\"NEVER\")] internal virtual void Note(string text) { } }\ninternal class IReader : Base",
        "internal override void Note(string text) => Log.Note(text);",
        "internal new void Note(string text) => Log.Note(text);")]
    public async Task introduction_refuses_a_target_the_compiler_omits(string name, string declaration, string omitted, string kept)
    {
        string Contracts(string note) => "namespace Fixture;\n" + declaration
            + "\n{\n    internal string ReadAllText(string path) => System.IO.File.ReadAllText(path);\n    " + note
            + "\n}\ninternal sealed class BclReader : IReader { }\n";
        Dictionary<string, string> With(string note) => new(StringComparer.Ordinal)
        {
            ["Contracts.cs"] = Contracts(note),
            ["Log.cs"] = Log,
            ["Consumer.Entry.cs"] = NoteEntry
        };
        using var keeping = await CreateAsync(With(kept), sourceId: NoteId, targetId: NoteTargetId);
        var converted = WithText(await IntroducedAsync(keeping, name), "Contracts.cs", Contracts(omitted));
        using var fixture = await CreateAsync(With(omitted), sourceId: NoteId, targetId: NoteTargetId);
        (await OutcomeAsync(fixture.Solution, CallersProbe)).ShouldBe("R3x|R7xx", name);
        (await OutcomeAsync(converted, CallersProbe)).ShouldBe("R3|R7", name);

        var plan = await PrepareAsync(fixture);

        await AssertRefusedAsync(fixture, plan, ["introduction.mapping"], name);
        plan.Sites.ShouldContain(site => site.Message.Contains("Target calls the compiler can omit", StringComparison.Ordinal), name);
    }

    // Only a private method can lack its partial implementation, so the consumer is nested in its type.
    [Theory]
    [InlineData("conditional method", "[System.Diagnostics.Conditional(\"NEVER\")] private void Note(string text) => Log.Note(text);")]
    [InlineData("partial method without an implementation", "partial void Note(string text);")]
    public async Task mapping_refuses_a_target_the_compiler_omits(string name, string target)
    {
        var consumer = Log + "internal sealed partial class Notes\n{\n    " + target + "\n"
            + "    internal sealed class Consumer\n    {\n        private readonly Notes _existing = new();\n"
            + "        internal string Read() { Log.Note(\"x\"); return Log.Seen; }\n    }\n}\n";
        using var fixture = await StaticDependencyReuseFixture.CreateAsync(consumer, callers:
            "namespace Fixture;\ninternal static class Callers { internal static string First(IReader input, string path) => new Notes.Consumer().Read(); }\n");
        (await OutcomeAsync(fixture.Solution, ReuseProbe)).ShouldBe("x", name);
        (await OutcomeAsync(WithText(fixture.Solution, "Consumer.cs", consumer.Replace("{ Log.Note(\"x\");", "{ this._existing.Note(\"x\");",
            StringComparison.Ordinal)), ReuseProbe)).ShouldBe("", name);

        var plan = await MapAsync(fixture, new StaticDependencySymbol(NoteId, fixture.Request.Mapping.Target.AssemblyIdentity),
            "Notes.Consumer", "M:Fixture.Notes.Note(System.String)");

        plan.Status.ShouldBe(StaticDependencyPlanStatus.Blocked, name);
        plan.Sites.ShouldContain(site => site.Code == "selection.mapping"
            && site.Message.Contains("Target calls the compiler can omit", StringComparison.Ordinal), name);
        plan.Changes.HasChanges.ShouldBeFalse(name);
        await fixture.AssertUntouchedAsync();
    }

    [Fact]
    public Task introduction_refuses_a_conditional_alias_of_the_source_type() => AssertIntroductionRefusedAsync(
        "conditional alias", "Usings.cs", "global using FileAlias = System.IO.File;\n",
        "#if OTHER\nglobal using FileAlias = Fixture.OtherFile;\n#else\nglobal using FileAlias = System.IO.File;\n#endif\n",
        "OTHER", new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["Consumer.cs"] = Root.Replace(FileAliasLine, "", StringComparison.Ordinal),
            ["OtherFile.cs"] = "namespace Fixture;\ninternal static class OtherFile { internal static string ReadAllText(string path) => \"OTHER\"; }\n"
        });

    [Fact]
    public Task introduction_refuses_a_conditional_type_that_hides_the_source_type() => AssertIntroductionRefusedAsync(
        "conditional type", "Shadow.cs", "",
        "#if OTHER\nnamespace Fixture;\ninternal static class FileAlias { internal static string ReadAllText(string path) => \"OTHER\"; }\n#endif\n",
        "OTHER");

    // A project sees the types of the projects it references, but not their global usings.
    [Theory]
    [InlineData("type in a referenced project", true, true)]
    [InlineData("type in an unrelated project", false, false)]
    [InlineData("global using in a referenced project", true, false)]
    public async Task introduction_judges_conditional_text_in_other_projects_by_what_the_consumer_sees(string name, bool referenced, bool refused)
    {
        var peer = name.StartsWith("type", StringComparison.Ordinal)
            ? "#if OTHER\nnamespace Fixture { public static class FileAlias { public static string ReadAllText(string path) => \"OTHER\"; } }\n#endif\n"
            : "#if OTHER\nglobal using FileAlias = System.IO.Path;\n#endif\nnamespace Peer { internal static class Other { } }\n";
        using var fixture = await CreateAsync();

        var plan = await PrepareWithPeerAsync(fixture, peer, referenced, async solution =>
        {
            foreach (var project in solution.Projects)
                solution = solution.WithProjectParseOptions(project.Id,
                    ((CSharpParseOptions)project.ParseOptions.ShouldNotBeNull()).WithPreprocessorSymbols("OTHER"));
            var document = StaticDependencyReuseFixture.Document(solution, "Consumer.cs");
            var call = (await document.GetSyntaxRootAsync()).ShouldNotBeNull().DescendantNodes().OfType<InvocationExpressionSyntax>().Single();
            (await document.GetSemanticModelAsync()).ShouldNotBeNull().GetSymbolInfo(call).Symbol.ShouldNotBeNull()
                .ContainingType.ToDisplayString().ShouldBe(refused ? "Fixture.FileAlias" : "System.IO.File", name);
        });

        plan.Status.ShouldBe(refused ? StaticDependencyPlanStatus.Blocked : StaticDependencyPlanStatus.Prepared, name);
        ShouldBlockWith(plan.Sites, refused ? ["introduction.conditional-compilation"] : [], name);
        if (refused)
            plan.Sites.ShouldContain(site => site.Code == $"introduction.conditional-compilation:{fixture.PathFor("Peer.cs")}:0", name);
    }

    // All of the interface is compiled here, so no text is inactive; the directive alone shows it.
    [Fact]
    public Task introduction_refuses_a_conditional_target_member() => AssertIntroductionRefusedAsync(
        "conditional target member", "Contracts.cs", StaticDependencyReuseFixture.Contracts,
        StaticDependencyReuseFixture.Contracts.Replace("    string ReadAllText(string path);",
            "#if !LEGACY\n    string ReadAllText(string path);\n#endif", StringComparison.Ordinal), "LEGACY");

    [Theory]
    [InlineData("attribute on the source", "Log.cs")]
    [InlineData("attribute on the method the target overrides", "Base.cs")]
    public async Task introduction_refuses_a_call_another_configuration_omits(string name, string file)
    {
        const string attribute = "#if OTHER\n    [System.Diagnostics.Conditional(\"NEVER\")]\n#endif\n";
        const string reader = "namespace Fixture;\ninternal class Base\n{\n    internal virtual void Note(string text) { }\n}\n";
        var files = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["Contracts.cs"] = "namespace Fixture;\ninternal class IReader : Base\n{\n"
                + "    internal string ReadAllText(string path) => System.IO.File.ReadAllText(path);\n"
                + "    internal override void Note(string text) => Log.Seen += text;\n}\ninternal sealed class BclReader : IReader { }\n",
            ["Base.cs"] = reader,
            ["Log.cs"] = Log,
            ["Consumer.Entry.cs"] = NoteEntry
        };
        var anchor = file == "Log.cs" ? "    internal static void Note" : "    internal virtual void Note";

        await AssertIntroductionRefusedAsync(name, file, files[file],
            files[file].Replace(anchor, attribute + anchor, StringComparison.Ordinal), "OTHER", files, NoteId, NoteTargetId);
    }

    // Another configuration lets a friend assembly construct the consumer, or names a moved position.
    [Theory]
    [InlineData("friend assembly", "[assembly: System.Runtime.CompilerServices.InternalsVisibleTo(\"Friend\")]",
        "System.Runtime.CompilerServices.InternalsVisibleToAttribute")]
    [InlineData("friend assembly through a using", "using System.Runtime.CompilerServices;\n[assembly: InternalsVisibleToAttribute(\"Friend\")]",
        "System.Runtime.CompilerServices.InternalsVisibleToAttribute")]
    [InlineData("interceptor", "[module: System.Runtime.CompilerServices.InterceptsLocation(\"x\", 1, 1)]\n"
        + "namespace System.Runtime.CompilerServices { internal sealed class InterceptsLocationAttribute : System.Attribute"
        + " { public InterceptsLocationAttribute(string filePath, int line, int character) { } } }",
        "System.Runtime.CompilerServices.InterceptsLocationAttribute")]
    public async Task introduction_refuses_inactive_attributes_it_refuses_when_active(string name, string text, string attribute)
    {
        var source = "#if OTHER\n" + text + "\n#endif\n";
        using var fixture = await CreateAsync(Override("Attributes.cs", source));
        var other = await StaticDependencyReuseFixture.AssertCompilesAsync(WithSymbols(fixture.Solution, "OTHER"));
        other.Assembly.GetAttributes().Concat(other.SourceModule.GetAttributes())
            .ShouldContain(item => item.AttributeClass!.ToDisplayString() == attribute, name);

        var plan = await PrepareAsync(fixture);

        await AssertRefusedAsync(fixture, plan, ["introduction.conditional-compilation"], name);
    }

    [Fact]
    public async Task introduction_reports_conditional_text_with_every_other_blocker()
    {
        var files = Override("Contracts.cs", StaticDependencyReuseFixture.Contracts.Replace("    string ReadAllText(string path);",
            "#if !LEGACY\n    string ReadAllText(string path);\n#endif", StringComparison.Ordinal));
        files["Other.cs"] = "namespace Fixture;\ninternal static class Other { internal static string Name => nameof(Consumer); }\n";
        using var fixture = await CreateAsync(files);

        var plan = await PrepareAsync(fixture);

        await AssertRefusedAsync(fixture, plan, ["introduction.conditional-compilation", "introduction.type-use"], "two causes");
    }

    // Conditional text that no selected call can bind to stays outside the refusal.
    [Theory]
    [InlineData("compiler support type", "#if OTHER\nnamespace System.Runtime.CompilerServices { internal static class IsExternalInit { } }\n#endif\n")]
    [InlineData("uses of the source type", "namespace Fixture;\ninternal static class Unrelated\n{\n#if !OTHER\n"
        + "    internal static bool Found(string path) => System.IO.File.Exists(path);\n#else\n"
        + "    internal static string Found(string path) => System.IO.File.ReadAllText(path);\n#endif\n}\n")]
    [InlineData("unconditional global using beside a conditional type",
        "global using System.Text;\n#if OTHER\nnamespace Fixture { internal sealed class Extra { } }\n#endif\n")]
    [InlineData("conditional ordinary using", "#if OTHER\nusing System.Linq;\n#endif\nnamespace Fixture;\ninternal static class Unrelated { internal static int One => 1; }\n")]
    public async Task prepares_beside_unrelated_conditional_text(string name, string source)
    {
        using var fixture = await CreateAsync(Override("Other.cs", source));
        await StaticDependencyReuseFixture.AssertCompilesAsync(WithSymbols(fixture.Solution, "OTHER"));

        var published = await AssertPreparedAsync(fixture, name);

        (await OutcomeAsync(published, CallersProbe, "OTHER")).ShouldBe(await OutcomeAsync(fixture.Solution, CallersProbe, "OTHER"), name);
    }

    [Theory]
    [InlineData("reuse", "conditional alias")]
    [InlineData("mapping", "conditional alias")]
    [InlineData("reuse", "conditional target member")]
    [InlineData("mapping", "conditional target member")]
    [InlineData("reuse", "conditional member of another consumer part")]
    [InlineData("mapping", "conditional member of another consumer part")]
    [InlineData("reuse", "conditional field in the changed document")]
    [InlineData("mapping", "conditional field in the changed document")]
    public async Task existing_fields_refuse_calls_that_another_configuration_binds_differently(string planner, string name)
    {
        var consumer = Reading("System.IO.File.ReadAllText(path)");
        var (file, conditional, symbol) = name switch
        {
            "conditional alias" => ("Callers.cs", "#if OTHER\nglobal using FileAlias = Fixture.OtherFile;\n#else\nglobal using FileAlias = System.IO.File;\n#endif\n"
                + StaticDependencyReuseFixture.Callers
                + "\ninternal static class OtherFile { internal static string ReadAllText(string path) => \"OTHER\"; }\n", "OTHER"),
            "conditional target member" => ("Contracts.cs", StaticDependencyReuseFixture.Contracts.Replace("    string ReadAllText(string path);",
                "#if !LEGACY\n    string ReadAllText(string path);\n#endif", StringComparison.Ordinal), "LEGACY"),
            "conditional member of another consumer part" => ("Callers.cs", StaticDependencyReuseFixture.Callers
                + "\ninternal sealed partial class Consumer\n{\n#if OTHER\n    private static OtherFile System => new();\n#endif\n}\n"
                + "internal sealed class OtherFile { internal OtherFile IO => this; internal OtherFile File => this;"
                + " internal string ReadAllText(string path) => \"OTHER\"; }\n", "OTHER"),
            _ => ("Consumer.cs", consumer.Replace("    private readonly IReader _existing;", "#if !OTHER\n    private readonly IReader _existing;\n#endif", StringComparison.Ordinal)
                .Replace("    { this._existing = supplied; }", "    {\n#if !OTHER\n        this._existing = supplied;\n#endif\n    }", StringComparison.Ordinal), "OTHER")
        };
        if (name == "conditional alias")
            consumer = Reading("FileAlias.ReadAllText(path)");
        if (file == "Consumer.cs")
            consumer = conditional;
        using var fixture = await StaticDependencyReuseFixture.CreateAsync(consumer,
            contracts: file == "Contracts.cs" ? conditional : null, callers: file == "Callers.cs" ? conditional : null);
        await AssertDiffersUnderAsync(fixture.Solution, Converted(fixture, consumer), ReuseProbe, symbol, name);

        var sites = await RefusedAsync(planner, fixture, name);

        var kind = (planner == "reuse" ? "introduction" : "selection") + ".conditional-compilation";
        Kinds(sites).ShouldBe([kind], name);
        sites.ShouldContain(site => site.Code == $"{kind}:{fixture.PathFor(file)}:{conditional.IndexOf("#if", StringComparison.Ordinal)}", name);
    }

    // The mapping service also accepts a target that the field's type inherits and a nested consumer. A
    // second base interface can make the call ambiguous, and a containing type can hide a name in it.
    [Theory]
    [InlineData("interface of the receiver type")]
    [InlineData("type that contains the consumer")]
    public async Task mapping_refuses_conditional_text_in_a_type_that_the_call_depends_on(string name)
    {
        var nested = name == "type that contains the consumer";
        var consumer = nested
            ? Reading("System.IO.File.ReadAllText(path)").Replace("internal sealed partial class Consumer",
                "internal sealed partial class Outer\n{\ninternal sealed class Consumer", StringComparison.Ordinal) + "}\n"
            : Reading("System.IO.File.ReadAllText(path)").Replace("IReader _existing", "IBoth _existing", StringComparison.Ordinal)
                .Replace("= supplied", "= (IBoth)supplied", StringComparison.Ordinal);
        var contracts = nested ? StaticDependencyReuseFixture.Contracts : StaticDependencyReuseFixture.Contracts.Replace(
            "class BclReader : IReader", "class BclReader : IBoth", StringComparison.Ordinal) + "\ninternal interface IBoth : IReader, ISecond { }\n";
        var callers = "namespace Fixture;\ninternal static class Callers { internal static string First(IReader input, string path) => new "
            + (nested ? "Outer." : "") + "Consumer(input, path).Read(path); }\n" + (nested
                ? "internal sealed partial class Outer\n{\n#if OTHER\n    private static OtherFile System => new();\n#endif\n}\n"
                    + "internal sealed class OtherFile { internal OtherFile IO => this; internal OtherFile File => this;"
                    + " internal string ReadAllText(string path) => \"OTHER\"; }\n"
                : "internal interface ISecond\n{\n#if OTHER\n    string ReadAllText(string path);\n#endif\n}\n");
        Task<StaticDependencyPlan> PlanAsync(StaticDependencyReuseFixture fixture) => MapAsync(fixture, fixture.Request.Mapping.Source,
            nested ? "Outer.Consumer" : "Consumer", StaticDependencyReuseFixture.TargetId);
        using (var unconditional = await StaticDependencyReuseFixture.CreateAsync(consumer, contracts: contracts,
                   callers: callers.Replace("#if OTHER", "/*", StringComparison.Ordinal).Replace("#endif", "*/", StringComparison.Ordinal)))
            (await PlanAsync(unconditional)).Status.ShouldBe(StaticDependencyPlanStatus.Prepared, name);
        using var fixture = await StaticDependencyReuseFixture.CreateAsync(consumer, contracts: contracts, callers: callers);
        await AssertDiffersUnderAsync(fixture.Solution, Converted(fixture, consumer), ReuseProbe, "OTHER", name);

        var plan = await PlanAsync(fixture);

        plan.Status.ShouldBe(StaticDependencyPlanStatus.Blocked, name);
        Kinds(plan.Sites).ShouldBe(["selection.conditional-compilation"], name);
        plan.Sites.ShouldContain(site => site.Code == "selection.conditional-compilation:"
            + $"{fixture.PathFor("Callers.cs")}:{callers.IndexOf("#if", StringComparison.Ordinal)}", name);
        plan.Changes.HasChanges.ShouldBeFalse(name);
        await fixture.AssertUntouchedAsync();
    }

    [Theory]
    [InlineData("reuse")]
    [InlineData("mapping")]
    public async Task existing_fields_prepare_beside_unrelated_conditional_text(string planner)
    {
        using var fixture = await StaticDependencyReuseFixture.CreateAsync(StaticDependencyReuseFixture.MethodOnlyConsumer,
            callers: StaticDependencyReuseFixture.Callers + "\ninternal static class Unrelated\n{\n#if OTHER\n"
                + "    internal static string Read(string path) => System.IO.File.ReadAllText(path);\n#endif\n}\n");

        var (status, sites) = await PlanAsync(planner, fixture);

        status.ShouldBe(StaticDependencyPlanStatus.Prepared, string.Join("; ", sites.Select(site => site.Code)));
    }

    // The compiler passes the text of the call to CallerArgumentExpression parameters.
    [Theory]
    [InlineData("reuse")]
    [InlineData("mapping")]
    public async Task existing_fields_refuse_a_changed_caller_argument_expression(string planner)
    {
        var consumer = ReadingThrough("""
                try
                {
                    System.ArgumentException.ThrowIfNullOrEmpty(System.IO.File.ReadAllText(path).Substring(1));
                    return "none";
                }
                catch (System.ArgumentException error) { return error.ParamName!; }
            """);
        using var fixture = await StaticDependencyReuseFixture.CreateAsync(consumer);
        (await OutcomeAsync(fixture.Solution, ReuseProbe)).ShouldBe("System.IO.File.ReadAllText(path).Substring(1)");
        (await OutcomeAsync(Converted(fixture, consumer), ReuseProbe)).ShouldBe("this._existing.ReadAllText(path).Substring(1)");

        var sites = await RefusedAsync(planner, fixture, "caller argument expression");

        var kind = (planner == "reuse" ? "introduction" : "selection") + ".compiler-defaults";
        Kinds(sites).ShouldBe([kind]);
        sites.ShouldContain(site => site.Code ==
            $"{kind}:{fixture.PathFor("Consumer.cs")}:{consumer.IndexOf("System.ArgumentException.Throw", StringComparison.Ordinal)}");
    }

    // A provider reads the expression tree of a query clause, so the method in it is a result.
    [Theory]
    [InlineData("reuse", "introduction.context")]
    [InlineData("mapping", "mapping.unsupported")]
    public async Task existing_fields_refuse_a_call_in_a_query_clause(string planner, string kind)
    {
        var consumer = "using System.Linq;\n" + ReadingThrough("""
                var query = from item in new[] { path }.AsQueryable() select System.IO.File.ReadAllText(item);
                return ((System.Linq.Expressions.MethodCallExpression)((System.Linq.Expressions.LambdaExpression)
                    ((System.Linq.Expressions.UnaryExpression)((System.Linq.Expressions.MethodCallExpression)query.Expression)
                        .Arguments[1]).Operand).Body).Method.DeclaringType!.Name;
            """);
        using var fixture = await ReferencingAsync(consumer, typeof(Queryable), typeof(System.Linq.Expressions.Expression));
        (await OutcomeAsync(fixture.Solution, ReuseProbe)).ShouldBe("File");
        (await OutcomeAsync(Converted(fixture, consumer), ReuseProbe)).ShouldBe("IReader");

        var sites = await RefusedAsync(planner, fixture, "query clause");

        Kinds(sites).ShouldBe([kind]);
        sites.ShouldContain(site => site.Code == kind && site.Message.Contains("deferred function", StringComparison.Ordinal));
    }

    // A query source runs where it stands, so it is not deferred.
    [Theory]
    [InlineData("reuse")]
    [InlineData("mapping")]
    public async Task existing_fields_prepare_a_call_in_the_source_of_a_query(string planner)
    {
        var consumer = "using System.Linq;\n" + ReadingThrough(
            "        return string.Concat(from item in System.IO.File.ReadAllText(path).ToCharArray() select item);");
        using var fixture = await StaticDependencyReuseFixture.CreateAsync(consumer);

        var (status, sites) = await PlanAsync(planner, fixture);

        status.ShouldBe(StaticDependencyPlanStatus.Prepared, string.Join("; ", sites.Select(site => site.Code)));
    }

    // Metadata readers share everyday member names but cannot construct a type.
    [Theory]
    [InlineData("ToArray", "new System.Collections.Generic.List<int> { 1, 2 }).ToArray()", "Metadata.BlobBuilder")]
    [InlineData("Parent", "new Node()).Parent", "Metadata.CustomAttribute")]
    [InlineData("GetContent", "new Node()).GetContent()", "PortableExecutable.PEMemoryBlock")]
    public async Task introduction_prepares_late_bound_names_that_only_metadata_readers_share(string member, string access, string reader)
    {
        using var fixture = await CreateAsync(Override("Other.cs", "namespace Fixture;\ninternal static class Scanner\n{\n"
            + "    internal static object Go() => ((dynamic)" + access + ";\n}\npublic sealed class Node { public int Parent => 5; public string GetContent() => \"\"; }\n"),
            dynamicBinder: true, referenced: [typeof(System.Reflection.Metadata.MetadataReader)]);
        (await StaticDependencyReuseFixture.AssertCompilesAsync(fixture.Solution)).GetTypeByMetadataName("System.Reflection." + reader)
            .ShouldNotBeNull(member).GetMembers(member).ShouldNotBeEmpty("the name must be one that a metadata reader declares");

        await AssertPreparedAsync(fixture, member);
    }

    private static string Reading(string call) => "namespace Fixture;\ninternal sealed partial class Consumer\n{\n"
        + "    private readonly IReader _existing;\n    internal Consumer(IReader supplied, string path)\n    { this._existing = supplied; }\n"
        + "    internal string Read(string path) => " + call + ";\n}\n";

    private static string ReadingThrough(string body) => "namespace Fixture;\ninternal sealed class Consumer\n{\n"
        + "    private readonly IReader _existing;\n    internal Consumer(IReader supplied, string path)\n    { this._existing = supplied; }\n"
        + "    internal string Read(string path)\n    {\n" + body + "\n    }\n}\n";

    // What the refused conversion would have written: the call on the existing field, nothing else.
    private static Solution Converted(StaticDependencyReuseFixture fixture, string consumer)
    {
        var converted = consumer.Replace("FileAlias.ReadAllText(", StaticCall, StringComparison.Ordinal)
            .Replace(StaticCall, "this._existing.ReadAllText(", StringComparison.Ordinal);
        converted.ShouldNotBe(consumer);
        return WithText(fixture.Solution, "Consumer.cs", converted);
    }

    private static Solution WithText(Solution solution, string file, string text) => solution.WithDocumentText(
        StaticDependencyReuseFixture.Document(solution, file).Id, SourceText.From(text));

    private static async Task<Solution> IntroducedAsync(StaticDependencyReuseFixture fixture, string because)
    {
        var plan = await PrepareAsync(fixture);
        plan.Status.ShouldBe(StaticDependencyPlanStatus.Prepared,
            because + ": " + string.Join("; ", plan.Sites.Select(site => site.Code)));
        return Published(fixture.Solution, plan);
    }

    // Plans the same program without the directive to learn what the refused introduction would write.
    private static async Task AssertIntroductionRefusedAsync(string name, string file, string plain, string conditional, string symbol,
        Dictionary<string, string>? others = null, string sourceId = StaticDependencyReuseFixture.SourceId,
        string targetId = StaticDependencyReuseFixture.TargetId)
    {
        conditional.ShouldNotBe(plain, name);
        Dictionary<string, string> With(string text) => new(others ?? [], StringComparer.Ordinal) { [file] = text };
        using var unconditional = await CreateAsync(With(plain), sourceId: sourceId, targetId: targetId);
        var converted = WithText(await IntroducedAsync(unconditional, name), file, conditional);
        using var fixture = await CreateAsync(With(conditional), sourceId: sourceId, targetId: targetId);
        await AssertDiffersUnderAsync(fixture.Solution, converted, CallersProbe, symbol, name);

        var plan = await PrepareAsync(fixture);

        await AssertRefusedAsync(fixture, plan, ["introduction.conditional-compilation"], name);
        plan.Sites.ShouldContain(site => site.Code == "introduction.conditional-compilation:"
            + $"{fixture.PathFor(file)}:{conditional.IndexOf("#if", StringComparison.Ordinal)}", name);
    }

    private static async Task AssertDiffersUnderAsync(Solution original, Solution converted, string probe, string symbol, string because)
    {
        (await OutcomeAsync(converted, probe)).ShouldBe(await OutcomeAsync(original, probe), because + " in the planned configuration");
        var before = await OutcomeAsync(original, probe, symbol);
        before.ShouldNotStartWith(DoesNotCompile, Case.Sensitive, because);
        (await OutcomeAsync(converted, probe, symbol)).ShouldNotBe(before, because);
    }

    private static Task<StaticDependencyPlan> MapAsync(StaticDependencyReuseFixture fixture, StaticDependencySymbol source,
        string consumer, string targetId)
    {
        var request = fixture.Request;
        var mapping = new StaticDependencyMethodMapping(request.Mapping.SchemaVersion, source, $"F:Fixture.{consumer}._existing",
            request.Mapping.Target with { DocumentationId = targetId }, request.Mapping.Preconditions);
        return new StaticDependencyMappingService().PrepareAsync(fixture.Solution, new StaticDependencyMappingRequest(mapping,
            request.Selection with { TypeDocumentationId = "T:Fixture." + consumer }, request.ExpectedSourceFingerprint));
    }

    private static async Task<(StaticDependencyPlanStatus Status, IReadOnlyList<StaticDependencySite> Sites)> PlanAsync(
        string planner, StaticDependencyReuseFixture fixture)
    {
        var request = fixture.Request;
        if (planner == "reuse")
        {
            var reuse = await PrepareAsync(fixture);
            reuse.Changes.HasChanges.ShouldBe(reuse.Status == StaticDependencyPlanStatus.Prepared);
            return (reuse.Status, reuse.Sites);
        }
        var mapping = new StaticDependencyMethodMapping(request.Mapping.SchemaVersion, request.Mapping.Source,
            StaticDependencyReuseFixture.FieldId, request.Mapping.Target, request.Mapping.Preconditions);
        var plan = await new StaticDependencyMappingService().PrepareAsync(fixture.Solution,
            new StaticDependencyMappingRequest(mapping, request.Selection, request.ExpectedSourceFingerprint));
        plan.Changes.HasChanges.ShouldBe(plan.Status == StaticDependencyPlanStatus.Prepared);
        return (plan.Status, plan.Sites);
    }

    private static async Task<IReadOnlyList<StaticDependencySite>> RefusedAsync(string planner, StaticDependencyReuseFixture fixture,
        string because)
    {
        var (status, sites) = await PlanAsync(planner, fixture);
        status.ShouldBe(StaticDependencyPlanStatus.Blocked, because);
        sites.Select(site => site.Id).ShouldBeUnique(because);
        return sites;
    }

    private static string[] Kinds(IEnumerable<StaticDependencySite> sites) =>
        BlockerKinds(sites).Where(kind => kind != "selection.blocked").ToArray();

    private static async Task<StaticDependencyReuseFixture> ReferencingAsync(string consumer, params Type[] types)
    {
        var created = await StaticDependencyReuseFixture.CreateAsync(StaticDependencyReuseFixture.MethodOnlyConsumer, acquire: false);
        var solution = WithText(created.Solution, "Consumer.cs", consumer);
        foreach (var type in types)
            solution = solution.AddMetadataReference(solution.ProjectIds.Single(), MetadataReference.CreateFromFile(type.Assembly.Location));
        created.Workspace.TryApplyChanges(solution).ShouldBeTrue();
        solution = created.Workspace.CurrentSolution;
        await StaticDependencyReuseFixture.AssertCompilesAsync(solution);
        await ExplicitWorkspaceAcquisition.AttachAsync(solution, [StaticDependencyReuseFixture.ProjectName]);
        await StaticDependencyReuseFixture.AssertCompleteAsync(solution);
        return created with
        {
            Solution = solution,
            Request = created.Request with { ExpectedSourceFingerprint = await SolutionRevision.ComputeAsync(solution) }
        };
    }
}
