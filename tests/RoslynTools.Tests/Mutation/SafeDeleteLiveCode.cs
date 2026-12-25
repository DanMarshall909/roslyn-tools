using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using RoslynTools.Core;
using RoslynTools.Services;
using RoslynTools.Tests.Infrastructure;
using Shouldly;

namespace RoslynTools.Tests.Mutation;

/// <summary>Deletions that leave no source reference behind but would still remove live code.</summary>
public sealed class SafeDeleteLiveCode(RtServicesFixture services) : IClassFixture<RtServicesFixture>
{
    private readonly RtServicesFixture _services = services;

    [Theory]
    [InlineData("Resource.DisposeAsync", "compiler", """
        public class Resource { public System.Threading.Tasks.ValueTask DisposeAsync() => default; }
        public class Caller { public async System.Threading.Tasks.Task Go() { await using var held = new Resource(); } }
        """)]
    [InlineData("Reader.Read", "outside", """
        public class Reader : System.IO.TextReader { public override int Read() => -1; }
        """)]
    [InlineData("Start.Main", "outside", """
        public static class Start { public static void Main() { } }
        """)]
    [InlineData("Failure.Message", "outside", """
        public class Failure : System.Exception { public override string Message => ""; }
        """)]
    [InlineData("Order.Reference", "attribute", """
        public class Order { [System.Text.Json.Serialization.JsonPropertyName("ref")] public string Reference { get; set; } = ""; }
        """)]
    [InlineData("Found", "reflectively", """
        public interface IFound { }
        public class Found : IFound { }
        public class Finder { public object Go() => typeof(IFound).Assembly.GetTypes(); }
        """)]
    public async Task refuses_a_symbol_that_can_be_used_without_a_reference(string symbol, string expected, string source)
    {
        var error = await RefuseAsync(symbol, source);

        error.Kind.ShouldBe(RtErrorKind.InvalidInput);
        error.Message.ShouldContain(symbol, Case.Sensitive);
        error.Message.ShouldContain(expected, Case.Sensitive);
    }

    [Fact]
    public async Task refuses_a_deletion_that_would_stop_the_solution_compiling()
    {
        var error = await RefuseAsync("Contract.Run", """
            public abstract class Contract { public abstract void Run(); }
            public class Implementation : Contract { public override void Run() { } }
            """);

        error.Kind.ShouldBe(RtErrorKind.InvalidInput);
        error.Message.ShouldContain("CS0115", Case.Sensitive);
        error.Context.ShouldNotBeNull();
        error.Context["error.0"].ShouldContain("CS0115", Case.Sensitive);
    }

    [Fact]
    public async Task refuses_a_deletion_that_causes_a_warning_the_project_treats_as_an_error()
    {
        const string source = """
            public class Counter
            {
                private int _count = 1;
                public void Dead() { System.Console.WriteLine(_count); }
            }
            """;
        using var builder = new AdhocProjectBuilder("App");
        builder.AddSource("App.cs", source);
        var (workspace, solution) = builder.Build();
        var project = solution.Projects.Single();
        solution = solution.WithProjectCompilationOptions(
            project.Id,
            project.CompilationOptions!.WithGeneralDiagnosticOption(ReportDiagnostic.Error));
        await ExplicitWorkspaceAcquisition.AttachAsync(solution, ["App"]);
        using (WorkspaceLoader.UseOverride(workspace, solution))
        {
            (await ExecuteAsync("Counter.Dead")).ShouldNotBeNull().Message.ShouldContain("CS0414", Case.Sensitive);
        }
    }

    [Theory]
    [InlineData("public class Holder { public void Dead() { } }")]
    [InlineData("""
        public class Holder
        {
        #if ONE
            public void Dead() { }
        #endif
        }
        """)]
    public async Task deletes_dead_code_shared_by_target_frameworks_or_seen_by_only_the_second(string source)
    {
        using var builder = new AdhocProjectBuilder("Library");
        builder.AddSource("Library.cs", source);
        builder.AddProject("LibraryOtherTarget").AddSource("../Library/Library.cs", source);
        var (workspace, solution) = builder.Build();
        solution = DefineSymbolOne(solution, "LibraryOtherTarget");
        await ExplicitWorkspaceAcquisition.AttachAsync(solution, ["Library", "LibraryOtherTarget"]);
        using (WorkspaceLoader.UseOverride(workspace, solution))
        {
            (await ExecuteAsync("Holder.Dead")).ShouldBeNull();
        }
    }

    [Fact]
    public async Task refuses_code_that_only_another_target_framework_uses()
    {
        const string library = "public class UsedByOne { public static void Go() { } }";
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
        solution = DefineSymbolOne(solution, "LibraryOtherTarget");
        await ExplicitWorkspaceAcquisition.AttachAsync(solution, ["Library", "LibraryOtherTarget"]);
        using (WorkspaceLoader.UseOverride(workspace, solution))
        {
            var error = await ExecuteAsync("UsedByOne");

            error.ShouldNotBeNull();
            error.Context.ShouldNotBeNull();
            error.Context["referenceCount"].ShouldBe("1");
            error.Context["reference.0.lineText"].ShouldContain("UsedByOne.Go()", Case.Sensitive);
        }
    }

    [Theory]
    [InlineData("Found", "reflectively", """
        public interface IFound { }
        public class Found
        #if ONE
            : IFound
        #endif
        { }
        """)]
    [InlineData("Order.Reference", "attribute", """
        public class Order
        {
        #if ONE
            [System.Text.Json.Serialization.JsonPropertyName("ref")]
        #endif
            public string Reference { get; set; } = "";
        }
        """)]
    [InlineData("Worker.Dispose", "outside", """
        public class Worker
        #if ONE
            : System.IDisposable
        #endif
        { public void Dispose() { } }
        """)]
    public async Task refuses_code_with_a_possible_unseen_use_in_only_one_target_framework(
        string symbol,
        string expected,
        string source)
    {
        foreach (var targetWithUse in new[] { "Library", "LibraryOtherTarget" })
        {
            using var builder = new AdhocProjectBuilder("Library");
            builder.AddSource("Library.cs", source);
            builder.AddProject("LibraryOtherTarget").AddSource("../Library/Library.cs", source);
            builder.AddProject("Host").ReferenceProject("Library").ReferenceProject("LibraryOtherTarget")
                .AddSource("Host.cs", """
                    public static class Host { public static object Go(System.Reflection.Assembly assembly) => assembly.GetTypes(); }
                    """);
            var (workspace, solution) = builder.Build();
            solution = DefineSymbolOne(solution, targetWithUse);
            await ExplicitWorkspaceAcquisition.AttachAsync(solution, ["Library", "LibraryOtherTarget", "Host"]);
            using (WorkspaceLoader.UseOverride(workspace, solution))
            {
                var error = (await ExecuteAsync(symbol)).ShouldNotBeNull($"{targetWithUse} may use it");

                error.Message.ShouldContain(expected, Case.Sensitive);
            }
        }
    }

    private static Solution DefineSymbolOne(Solution solution, string projectName)
    {
        var project = solution.Projects.Single(candidate => candidate.Name == projectName);
        return solution.WithProjectParseOptions(
            project.Id,
            ((CSharpParseOptions)project.ParseOptions!).WithPreprocessorSymbols("ONE"));
    }

    private async Task<RtError> RefuseAsync(string symbol, string source)
    {
        using var builder = new AdhocProjectBuilder("App");
        builder.AddSource("App.cs", source);
        var (workspace, solution) = builder.Build();
        await ExplicitWorkspaceAcquisition.AttachAsync(solution, ["App"]);
        using (WorkspaceLoader.UseOverride(workspace, solution))
        {
            return (await ExecuteAsync(symbol)).ShouldNotBeNull("the deletion must be refused");
        }
    }

    private async Task<RtError?> ExecuteAsync(string symbol)
    {
        var result = await _services.Resolve<SafeDeleteOperation>()
            .ExecuteAsync(new SafeDeleteRequest(symbol, null, "ignored"));
        return result.Match(_ => (RtError?)null, failure => failure);
    }
}
