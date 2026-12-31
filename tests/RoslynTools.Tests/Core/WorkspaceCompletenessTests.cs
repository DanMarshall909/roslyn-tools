using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;
using RoslynTools.Core;
using Shouldly;

namespace RoslynTools.Tests.Infrastructure;

/// <summary>
/// Issue #128, remedy 4. Machine diagnostics must retain every affected project and error.
/// </summary>
public sealed class WorkspaceCompletenessTests
{
    /// <summary>
    /// Enough broken declarations to exhaust any fixed diagnostic budget on their own.
    /// </summary>
    private static string ManyErrors(int count) =>
        string.Join(
            Environment.NewLine,
            Enumerable.Range(0, count).Select(i => $"public class Broken{i} : NoSuchBaseType{i} {{ }}"));

    [Fact]
    public async Task every_project_that_failed_to_compile_is_named()
    {
        using var builder = new AdhocProjectBuilder("Empty");
        builder.AddProject("Noisy").AddSource("Noisy.cs", ManyErrors(40));
        builder.AddProject("Quiet").AddSource("Quiet.cs", ManyErrors(1));
        var (workspace, solution) = builder.Build();
        using (workspace)
        {
            var completeness = await WorkspaceCompleteness.AssessSemanticAsync(solution, default);

            completeness.State.ShouldBe(WorkspaceCompletenessState.Partial);
            completeness.FailedProjects.ShouldContain(
                project => Path.GetFileNameWithoutExtension(project) == "Quiet");
            completeness.StructuredDiagnostics.ShouldContain(
                diagnostic => diagnostic.ProjectPath != null
                    && Path.GetFileNameWithoutExtension(diagnostic.ProjectPath) == "Quiet");
        }
    }

    [Fact]
    public async Task machine_diagnostics_retain_every_compiler_error()
    {
        using var builder = new AdhocProjectBuilder("Noisy");
        builder.AddSource("Noisy.cs", ManyErrors(40));
        var (workspace, solution) = builder.Build();
        using (workspace)
        {
            var completeness = await WorkspaceCompleteness.AssessSemanticAsync(solution, default);

            completeness.StructuredDiagnostics.Count(diagnostic => diagnostic.Origin == "compiler"
                && diagnostic.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error)
                .ShouldBeGreaterThanOrEqualTo(40);
            completeness.Diagnostics.ShouldNotContain(
                diagnostic => diagnostic.Contains("truncated", StringComparison.Ordinal));
        }
    }

    [Fact]
    public async Task compiler_errors_are_collected_once_for_a_loaded_solution()
    {
        using var builder = new AdhocProjectBuilder("Noisy");
        builder.AddSource("Noisy.cs", ManyErrors(1));
        var (workspace, solution) = builder.Build();
        using (workspace)
        {
            var first = await WorkspaceCompleteness.AssessSemanticAsync(solution, default);
            var second = await WorkspaceCompleteness.AssessSemanticAsync(solution, default);

            CompilerErrors(second).ShouldHaveSingleItem()
                .ShouldBeSameAs(CompilerErrors(first).ShouldHaveSingleItem());
            second.State.ShouldBe(first.State);
            second.FailedProjects.ShouldHaveSingleItem().ShouldBe(first.FailedProjects.ShouldHaveSingleItem());
            second.Diagnostics.ShouldBe(first.Diagnostics);
        }
    }

    [Fact]
    public async Task a_cancelled_query_leaves_the_errors_for_the_next_one()
    {
        using var builder = new AdhocProjectBuilder("Noisy");
        builder.AddSource("Noisy.cs", ManyErrors(1));
        var (workspace, solution) = builder.Build();
        using (workspace)
        {
            using var cancelled = new CancellationTokenSource();
            var assessment = WorkspaceCompleteness.AssessSemanticAsync(solution, cancelled.Token);
            await cancelled.CancelAsync();
            await Record.ExceptionAsync(() => assessment);

            CompilerErrors(await WorkspaceCompleteness.AssessSemanticAsync(solution, default)).ShouldHaveSingleItem();
        }
    }

    [Theory]
    [InlineData("public class Noisy { }", 0)]
    [InlineData("public class Broken0 : NoSuchBaseType0 { } public class Broken1 : NoSuchBaseType1 { }", 2)]
    public async Task a_changed_solution_is_compiled_again(string changedText, int expectedErrors)
    {
        using var builder = new AdhocProjectBuilder("Noisy");
        builder.AddSource("Noisy.cs", ManyErrors(1));
        var (workspace, solution) = builder.Build();
        using (workspace)
        {
            CompilerErrors(await WorkspaceCompleteness.AssessSemanticAsync(solution, default)).ShouldHaveSingleItem();
            var document = solution.Projects.Single().Documents.Single(item => item.Name == "Noisy.cs");
            var changed = solution.WithDocumentText(document.Id, SourceText.From(changedText));

            CompilerErrors(await WorkspaceCompleteness.AssessSemanticAsync(changed, default))
                .Length.ShouldBe(expectedErrors);
        }
    }

    [Fact]
    public async Task a_change_in_a_referenced_project_compiles_its_dependents_again()
    {
        using var builder = new AdhocProjectBuilder("Library");
        builder.AddSource("Shared.cs", "public class Shared { }");
        builder.AddProject("Consumer").AddSource("Consumer.cs", "public class Consumer : Shared { }");
        var (workspace, built) = builder.Build();
        using (workspace)
        {
            var library = built.Projects.Single(project => project.Name == "Library");
            var consumer = built.Projects.Single(project => project.Name == "Consumer");
            var solution = built.AddProjectReference(consumer.Id, new ProjectReference(library.Id));
            CompilerErrors(await WorkspaceCompleteness.AssessSemanticAsync(solution, default)).ShouldBeEmpty();
            var shared = library.Documents.Single(item => item.Name == "Shared.cs");
            var changed = solution.WithDocumentText(shared.Id, SourceText.From("public class Renamed { }"));

            CompilerErrors(await WorkspaceCompleteness.AssessSemanticAsync(changed, default))
                .ShouldHaveSingleItem().ProjectPath.ShouldBe(WorkspaceCompleteness.ProjectIdentity(consumer));
        }
    }

    private static WorkspaceAcquisitionDiagnostic[] CompilerErrors(WorkspaceCompleteness completeness) =>
        completeness.StructuredDiagnostics
            .Where(diagnostic => diagnostic is { Origin: "compiler", Severity: DiagnosticSeverity.Error })
            .ToArray();

    [Fact]
    public async Task a_solution_without_acquisition_receipts_remains_partial_even_when_it_compiles()
    {
        using var builder = new AdhocProjectBuilder("Healthy");
        builder.AddSource("Healthy.cs", "public class Healthy { }");
        var (workspace, solution) = builder.Build();
        using (workspace)
        {
            var completeness = await WorkspaceCompleteness.AssessSemanticAsync(solution, default);

            completeness.State.ShouldBe(WorkspaceCompletenessState.Partial);
            completeness.StructuredDiagnostics.ShouldNotContain(
                diagnostic => diagnostic.Origin == "compiler"
                    && diagnostic.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error);
        }
    }
}
