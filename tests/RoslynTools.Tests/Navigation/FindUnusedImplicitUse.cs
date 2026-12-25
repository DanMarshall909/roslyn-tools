using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using RoslynTools.Services;
using Shouldly;

namespace RoslynTools.Tests.Navigation;

/// <summary>
/// The compiler and frameworks call members no source expression names. Each fixture below uses the
/// member it declares, so a high-confidence finding would be advice to delete live code.
/// </summary>
public sealed class FindUnusedImplicitUse
{
    [Theory]
    [InlineData("GetResult", """
        public class Awaitable { public Awaiter GetAwaiter() => new(); }
        public class Awaiter : System.Runtime.CompilerServices.INotifyCompletion
        {
            public bool IsCompleted => true;
            public void GetResult() { }
            public void OnCompleted(System.Action next) { }
        }
        public class Caller { public async System.Threading.Tasks.Task Go() { await new Awaitable(); } }
        """)]
    [InlineData("AppendLiteral AppendFormatted", """
        [System.Runtime.CompilerServices.InterpolatedStringHandler]
        public ref struct Handler
        {
            public Handler(int literalLength, int formattedCount) { }
            public void AppendLiteral(string text) { }
            public void AppendFormatted<T>(T value) { }
        }
        public class Caller { void Log(Handler handler) { } public void Go() => Log($"x{1}"); }
        """)]
    [InlineData("DisposeAsync", """
        public class Resource { public System.Threading.Tasks.ValueTask DisposeAsync() => default; }
        public class Caller { public async System.Threading.Tasks.Task Go() { await using var held = new Resource(); } }
        """)]
    [InlineData("GetAsyncEnumerator MoveNextAsync", """
        public class Sequence { public Enumerator GetAsyncEnumerator() => new(); }
        public class Enumerator
        {
            public int Current => 1;
            public System.Threading.Tasks.ValueTask<bool> MoveNextAsync() => new(false);
        }
        public class Caller { public async System.Threading.Tasks.Task Go() { await foreach (var item in new Sequence()) { } } }
        """)]
    [InlineData("GetPinnableReference", """
        public class Pinned { private int _value; public ref int GetPinnableReference() => ref _value; }
        public class Caller { public unsafe void Go() { fixed (int* pointer = new Pinned()) { } } }
        """)]
    [InlineData("Slice", """
        public class Text { public int Length => 3; public Text Slice(int start, int length) => this; public int this[int i] => i; }
        public class Caller { public Text Go(Text text) => text[1..2]; }
        """)]
    [InlineData("Select Where", """
        public class Query
        {
            public Query Select(System.Func<int, int> map) => this;
            public Query Where(System.Func<int, bool> test) => this;
        }
        public class Caller { public Query Go() => from x in new Query() where x > 1 select x + 1; }
        """)]
    [InlineData("Create", """
        [System.Runtime.CompilerServices.CollectionBuilder(typeof(BagBuilder), "Create")]
        public class Bag : System.Collections.Generic.IEnumerable<int>
        {
            public System.Collections.Generic.IEnumerator<int> GetEnumerator() => null!;
            System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => null!;
        }
        public static class BagBuilder { public static Bag Create(System.ReadOnlySpan<int> items) => new(); }
        public class Caller { public Bag Go() => [1, 2]; }
        """)]
    [InlineData("Create Start SetStateMachine SetResult SetException AwaitOnCompleted AwaitUnsafeOnCompleted", """
        using System.Runtime.CompilerServices;
        [AsyncMethodBuilder(typeof(Builder))] public struct Job { }
        public struct Builder
        {
            public static Builder Create() => default;
            public Job Task => default;
            public void Start<T>(ref T machine) where T : IAsyncStateMachine { }
            public void SetStateMachine(IAsyncStateMachine machine) { }
            public void SetResult() { }
            public void SetException(System.Exception error) { }
            public void AwaitOnCompleted<A, M>(ref A awaiter, ref M machine)
                where A : INotifyCompletion where M : IAsyncStateMachine { }
            public void AwaitUnsafeOnCompleted<A, M>(ref A awaiter, ref M machine)
                where A : ICriticalNotifyCompletion where M : IAsyncStateMachine { }
        }
        public class Caller { public async Job Go() { await System.Threading.Tasks.Task.Yield(); } }
        """)]
    [InlineData("PrintMembers", """
        public record Money(int Amount)
        {
            protected virtual bool PrintMembers(System.Text.StringBuilder text) => true;
        }
        public class Caller { public string Go() => new Money(1).ToString(); }
        """)]
    [InlineData("Dispose", """
        public class Sequence { public Enumerator GetEnumerator() => new(); }
        public ref struct Enumerator { public int Current => 1; public bool MoveNext() => false; public void Dispose() { } }
        public class Caller { public void Go() { foreach (var item in new Sequence()) { } } }
        """)]
    [InlineData("GetEnumerator MoveNext", """
        public class Sequence { public Enumerator GetEnumerator() => new(); }
        public class Enumerator { public int Current => 1; public bool MoveNext() => false; }
        public class Caller { public void Go() { foreach (var item in new Sequence()) { } } }
        """)]
    [InlineData("GetEnumerator MoveNext", """
        public class Sequence { }
        public static class Extensions { public static Enumerator GetEnumerator(this Sequence sequence) => new(); }
        public class Enumerator { public int Current => 1; public bool MoveNext() => false; }
        public class Caller { public void Go() { foreach (var item in new Sequence()) { } } }
        """)]
    [InlineData("GetEnumerator MoveNext", """
        public class Sequence { public Enumerator GetEnumerator() => new(); }
        public class Enumerator { public (int, int) Current => (1, 2); public bool MoveNext() => false; }
        public class Caller { public void Go() { foreach (var (left, right) in new Sequence()) { } } }
        """)]
    [InlineData("GetEnumerator MoveNext", """
        public class Sequence { public Enumerator GetEnumerator() => new(); }
        public class Enumerator { public int Current => 1; public bool MoveNext() => false; }
        public class Caller { public int[] Go() => [.. new Sequence()]; }
        """)]
    [InlineData("GetAwaiter", """
        public class Awaitable { }
        public static class Extensions
        {
            public static System.Runtime.CompilerServices.TaskAwaiter GetAwaiter(this Awaitable awaitable) => default;
        }
        public class Caller { public async System.Threading.Tasks.Task Go() { await new Awaitable(); } }
        """)]
    [InlineData("GetAwaiter", """
        public class Disposal { public System.Runtime.CompilerServices.TaskAwaiter GetAwaiter() => default; }
        public class Resource { public Disposal DisposeAsync() => new(); }
        public class Caller { public async System.Threading.Tasks.Task Go() { await using var held = new Resource(); } }
        """)]
    [InlineData("GetAwaiter", """
        public class Step { public System.Runtime.CompilerServices.TaskAwaiter<bool> GetAwaiter() => default; }
        public class Sequence { public Enumerator GetAsyncEnumerator() => new(); }
        public class Enumerator { public int Current => 1; public Step MoveNextAsync() => new(); }
        public class Caller { public async System.Threading.Tasks.Task Go() { await foreach (var item in new Sequence()) { } } }
        """)]
    [InlineData("Deconstruct", """
        public class Pair { public void Deconstruct(out int left, out int right) { left = right = 1; } }
        public class Caller { public bool Go(Pair pair) => pair is (1, 2); }
        """)]
    [InlineData("Add", """
        public class Bag : System.Collections.IEnumerable
        {
            public void Add(int item) { }
            public System.Collections.IEnumerator GetEnumerator() => null!;
        }
        public class Caller { public Bag Go() => [1, 2]; }
        """)]
    [InlineData("FromNative", """
        public static class Exports
        {
            [System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "from_native")]
            public static int FromNative(int value) => value;
        }
        """)]
    [InlineData("Restore", """
        public class Saved
        {
            [System.Runtime.Serialization.OnDeserialized]
            private void Restore(System.Runtime.Serialization.StreamingContext context) { }
        }
        """)]
    public async Task members_called_without_being_named_are_never_high_confidence(string members, string source)
    {
        var findings = await AnalyzeAsync(source);

        foreach (var member in members.Split(' '))
        {
            findings.ShouldNotContain(
                finding => finding.Name == member && finding.Confidence == UnusedConfidence.High,
                $"'{member}' is live, so a high-confidence finding would offer to delete it");
        }
    }

    [Fact]
    public async Task a_low_confidence_finding_says_what_may_be_calling_the_member()
    {
        var findings = await AnalyzeAsync(
            "public class Resource { public System.Threading.Tasks.ValueTask DisposeAsync() => default; }");

        var finding = findings.Single(candidate => candidate.Name == "DisposeAsync");
        finding.Confidence.ShouldBe(UnusedConfidence.Low);
        finding.Reason.ShouldBe(UnusedReason.CompilerPattern);
    }

    [Fact]
    public async Task ordinary_members_that_only_share_a_pattern_name_stay_high_confidence()
    {
        var findings = await AnalyzeAsync("""
            public class Plain
            {
                public void Create() { }
                public void Start() { }
                public void Dispose() { }
                public void AppendLiteral() { }
                public bool PrintMembers() => true;
                public bool MoveNext(int steps) => true;
                public object GetEnumerator(string filter) => this;
                [System.Obsolete] public void Old() { }
            }
            """);

        foreach (var member in new[] { "Create", "Start", "Dispose", "AppendLiteral", "PrintMembers", "MoveNext", "GetEnumerator", "Old" })
        {
            findings.Single(candidate => candidate.Name == member).Confidence.ShouldBe(UnusedConfidence.High);
        }
    }

    [Theory]
    [InlineData("[Framework.Run]")]
    [InlineData("[LocalRun]")]
    public async Task members_carrying_a_framework_attribute_and_their_types_are_low_confidence(string usage)
    {
        var findings = await AnalyzeAsync($$"""
            public class LocalRunAttribute : Framework.RunAttribute { }
            public class Suite { {{usage}} public void Checks_the_total() { } }
            """, withFramework: true);

        foreach (var name in new[] { "Suite", "Checks_the_total" })
        {
            var finding = findings.Single(candidate => candidate.Name == name);
            finding.Confidence.ShouldBe(UnusedConfidence.Low);
            finding.Reason.ShouldBe(UnusedReason.FrameworkAttribute);
        }
    }

    [Fact]
    public async Task public_controller_actions_are_low_confidence_without_a_route_attribute()
    {
        var findings = await AnalyzeAsync("""
            public abstract class ControllerBase { }
            public class OrdersController : ControllerBase
            {
                public string Index() => "";
                private void Helper() { }
            }
            """);

        findings.Single(candidate => candidate.Name == "Index").Confidence.ShouldBe(UnusedConfidence.Low);
        findings.Single(candidate => candidate.Name == "Helper").Confidence.ShouldBe(UnusedConfidence.High);
    }

    [Fact]
    public async Task an_extension_block_is_not_reported_as_an_unused_type()
    {
        var findings = await AnalyzeAsync("""
            public static class Extensions { extension(string text) { public bool Blank() => text.Length == 0; } }
            public class Caller { public bool Go() => "".Blank(); }
            """);

        findings.ShouldNotContain(finding => finding.Name.Length == 0);
        findings.ShouldNotContain(finding => finding.Name == "Blank");
        findings.ShouldNotContain(finding => finding.Name == "Extensions");
    }

    [Fact]
    public async Task code_used_by_only_one_target_framework_is_live_and_dead_code_is_reported_once()
    {
        const string library = "public class UsedByOne { public static void Go() { } } public class UsedByNone { }";
        const string caller = """
            public class Caller
            {
            #if ONE
                public void Run() => UsedByOne.Go();
            #endif
            }
            """;
        using var builder = new AdhocProjectBuilder("Library");
        builder.AddSource("Library.cs", library).AddSource("Caller.cs", caller);
        builder.AddProject("LibraryOtherTarget")
            .AddSource("../Library/Library.cs", library)
            .AddSource("../Library/Caller.cs", caller);
        var (workspace, solution) = builder.Build();
        using (workspace)
        {
            var target = solution.Projects.Single(project => project.Name == "Library");
            solution = solution.WithProjectParseOptions(
                target.Id,
                ((CSharpParseOptions)target.ParseOptions!).WithPreprocessorSymbols("ONE"));

            var findings = await new FindUnusedService().AnalyzeAsync(solution);

            findings.ShouldNotContain(finding => finding.Name == "UsedByOne");
            findings.ShouldNotContain(finding => finding.Name == "Go");
            findings.Count(finding => finding.Name == "UsedByNone").ShouldBe(1);
        }
    }

    [Fact]
    public async Task code_with_an_attribute_in_only_one_target_framework_is_still_matched_across_targets()
    {
        const string library = """
            public class MarkAttribute : System.Attribute { }
            #if ONE
            [Mark]
            #endif
            public class UsedByOne { }
            """;
        const string caller = """
            public class Caller
            {
            #if ONE
                public object Run() => new UsedByOne();
            #endif
            }
            """;
        using var builder = new AdhocProjectBuilder("Library");
        builder.AddSource("Library.cs", library).AddSource("Caller.cs", caller);
        builder.AddProject("LibraryOtherTarget")
            .AddSource("../Library/Library.cs", library)
            .AddSource("../Library/Caller.cs", caller);
        var (workspace, solution) = builder.Build();
        using (workspace)
        {
            var target = solution.Projects.Single(project => project.Name == "Library");
            solution = solution.WithProjectParseOptions(
                target.Id,
                ((CSharpParseOptions)target.ParseOptions!).WithPreprocessorSymbols("ONE"));

            var findings = await new FindUnusedService().AnalyzeAsync(solution);

            findings.ShouldNotContain(finding => finding.Name == "UsedByOne");
        }
    }

    [Theory]
    [InlineData("InvokeAsync", "public class HttpContext { } public class Gate { public void InvokeAsync(HttpContext context) { } }")]
    [InlineData("Send", "public class Hub { } public class Chat : Hub { public void Send(string text) { } }")]
    [InlineData("OnGet", "public class PageModel { } public class IndexPage : PageModel { public void OnGet() { } }")]
    [InlineData("Summary", "public class ViewComponent { } public class Summary : ViewComponent { }")]
    [InlineData("Configure", "public interface IApplicationBuilder { } public class Host { public void Configure(IApplicationBuilder app) { } }")]
    public async Task members_a_web_framework_calls_by_convention_are_low_confidence(string name, string source)
    {
        var finding = (await AnalyzeAsync(source)).Single(candidate => candidate.Name == name);

        finding.Confidence.ShouldBe(UnusedConfidence.Low);
        finding.Reason.ShouldBe(UnusedReason.FrameworkConvention);
    }

    [Fact]
    public async Task a_same_named_member_without_the_convention_stays_high()
    {
        var findings = await AnalyzeAsync("public class Gate { public void InvokeAsync(string text) { } public void Configure() { } }");

        findings.Where(candidate => candidate.Kind == "method")
            .ShouldAllBe(candidate => candidate.Confidence == UnusedConfidence.High);
    }

    [Fact]
    public async Task inherited_and_overridden_framework_attributes_are_low_confidence()
    {
        var findings = await AnalyzeAsync("""
            public abstract class ContractTests
            {
                [Framework.Run] public void Checks() { }
                [Framework.Run] public virtual void Varies() { }
            }
            public class FirstTests : ContractTests { public override void Varies() { } }
            """, withFramework: true);

        findings.ShouldNotBeEmpty();
        findings.ShouldContain(finding => finding.Name == "FirstTests");
        findings.ShouldAllBe(finding => finding.Confidence == UnusedConfidence.Low);
    }

    [Fact]
    public async Task a_cmdlet_is_low_confidence()
    {
        var findings = await AnalyzeAsync(
            "[System.Management.Automation.Cmdlet] public class GetThing { }",
            withFramework: true);

        findings.Single(finding => finding.Name == "GetThing").Confidence.ShouldBe(UnusedConfidence.Low);
    }

    [Fact]
    public async Task a_type_the_compiler_looks_up_by_name_is_low_confidence()
    {
        var findings = await AnalyzeAsync("namespace System.Runtime.CompilerServices { internal static class IsExternalInit { } }");

        var finding = findings.Single(candidate => candidate.Name == "IsExternalInit");
        finding.Confidence.ShouldBe(UnusedConfidence.Low);
        finding.Reason.ShouldBe(UnusedReason.CompilerPattern);
    }

    [Fact]
    public async Task a_partial_program_beside_top_level_statements_is_live()
    {
        var findings = await AnalyzeAsync("""
            System.Console.WriteLine(Greeting());
            public partial class Program { private static string Greeting() => "hello"; }
            """, outputKind: OutputKind.ConsoleApplication);

        findings.ShouldBeEmpty();
    }

    [Theory]
    [InlineData("typeof(IHandler).Assembly.GetTypes()", UnusedConfidence.High)]
    [InlineData("typeof(IHandler).Assembly.DefinedTypes", UnusedConfidence.High)]
    [InlineData("ApplyConfigurationsFromAssembly(typeof(IHandler).Assembly)", UnusedConfidence.High)]
    [InlineData("FromAssemblies(typeof(IHandler).Assembly)", UnusedConfidence.Low)]
    public async Task a_scan_reaches_the_projects_the_scanning_project_references(string scan, string plainConfidence)
    {
        using var builder = new AdhocProjectBuilder("Host");
        builder.AddSource("Host.cs", $$"""
            public static class Host
            {
                public static object Go() => {{scan}};
                private static object ApplyConfigurationsFromAssembly(System.Reflection.Assembly assembly) => assembly;
                private static object FromAssemblies(System.Reflection.Assembly assembly) => assembly;
            }
            """);
        builder.AddProject("Host").ReferenceProject("Handlers");
        builder.AddProject("Handlers").AddSource("Handlers.cs", """
            public interface IHandler { }
            public class FirstHandler : IHandler { }
            public class Plain { }
            """);
        builder.AddProject("Unrelated").AddSource("Unrelated.cs", "public interface IOther { } public class Elsewhere : IOther { }");
        var (workspace, solution) = builder.Build();
        using (workspace)
        {
            var findings = await new FindUnusedService().AnalyzeAsync(solution, "types");

            findings.Single(finding => finding.Name == "FirstHandler").Confidence.ShouldBe(UnusedConfidence.Low);
            findings.Single(finding => finding.Name == "Plain").Confidence.ShouldBe(plainConfidence);
            findings.Single(finding => finding.Name == "Elsewhere").Confidence.ShouldBe(UnusedConfidence.High);
        }
    }

    [Theory]
    [InlineData("assembly.GetTypes()")]
    [InlineData("FromAssemblies(assembly)")]
    public async Task a_scan_inside_a_shared_helper_reaches_the_projects_its_callers_reference(string scan)
    {
        using var builder = new AdhocProjectBuilder("Infra");
        builder.AddSource("Runner.cs", $$"""
            public interface IHandler { }
            public static class Runner
            {
                public static object RunAll(System.Reflection.Assembly assembly) => {{scan}};
                private static object FromAssemblies(System.Reflection.Assembly assembly) => assembly;
            }
            """);
        builder.AddProject("Handlers").ReferenceProject("Infra")
            .AddSource("Handlers.cs", "public class OrderHandler : IHandler { } public class Marker { } public class Plain { } public record PlainRecord(int Total);");
        builder.AddProject("Host").ReferenceProject("Infra").ReferenceProject("Handlers")
            .AddSource("Host.cs", "public static class Host { public static object Go() => Runner.RunAll(typeof(Marker).Assembly); }");
        var (workspace, solution) = builder.Build();
        using (workspace)
        {
            var findings = await new FindUnusedService().AnalyzeAsync(solution, "types");

            findings.Single(finding => finding.Name == "OrderHandler").Confidence.ShouldBe(UnusedConfidence.Low);
            findings.Single(finding => finding.Name == "Plain").Confidence.ShouldBe(UnusedConfidence.High);
            findings.Single(finding => finding.Name == "PlainRecord").Confidence.ShouldBe(UnusedConfidence.High);
        }
    }

    private static async Task<List<UnusedSymbol>> AnalyzeAsync(
        string source,
        bool withFramework = false,
        OutputKind outputKind = OutputKind.DynamicallyLinkedLibrary)
    {
        using var builder = new AdhocProjectBuilder(languageVersion: LanguageVersion.Preview);
        builder.AddSource("Fixture.cs", source);
        var (workspace, solution) = builder.Build();
        using (workspace)
        {
            var project = solution.Projects.Single();
            solution = solution.WithProjectCompilationOptions(
                project.Id,
                ((CSharpCompilationOptions)project.CompilationOptions!).WithAllowUnsafe(true).WithOutputKind(outputKind));
            if (withFramework)
            {
                solution = solution.AddMetadataReference(project.Id, CompileFramework(project));
            }

            var compilation = (await solution.Projects.Single().GetCompilationAsync()).ShouldNotBeNull();
            compilation.GetDiagnostics()
                .Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
                .ShouldBeEmpty();
            return await new FindUnusedService().AnalyzeAsync(solution);
        }
    }

    private static PortableExecutableReference CompileFramework(Project project)
    {
        using var image = new MemoryStream();
        CSharpCompilation.Create(
                "Framework",
                [CSharpSyntaxTree.ParseText("""
                    namespace Framework { public class RunAttribute : System.Attribute { } }
                    namespace System.Management.Automation { public class CmdletAttribute : System.Attribute { } }
                    """)],
                project.MetadataReferences,
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary))
            .Emit(image)
            .Success.ShouldBeTrue();
        return MetadataReference.CreateFromImage(image.ToArray());
    }
}
