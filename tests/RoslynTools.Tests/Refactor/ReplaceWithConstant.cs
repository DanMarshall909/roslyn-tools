using Microsoft.CodeAnalysis;
using RoslynTools.Core;
using RoslynTools.Services;
using Shouldly;

namespace RoslynTools.Tests.Refactor;

public sealed class ReplaceWithConstant
{
    private const string Constant = "Lib.WordXml.ParagraphProperties";

    private const string WordXmlSource = """
                                         namespace Lib;

                                         public static class WordXml
                                         {
                                             public const string ParagraphProperties = "pPr";
                                             private const string Hidden = "hidden-value";

                                             public static string Same() => "pPr";
                                             public static string Other() => "rPr";
                                         }
                                         """;

    private const string ReaderSource = """
                                        namespace App;

                                        public class Reader
                                        {
                                            private const string Alias = "pPr";

                                            public string First() => "pPr";
                                            public string Second() => "pPr";
                                            public string Hidden() => "hidden-value";
                                        }
                                        """;

    private const string UnrelatedSource = """
                                           namespace Unrelated;

                                           public class Elsewhere
                                           {
                                               public string Value() => "pPr";
                                           }
                                           """;

    [Fact]
    public async Task replaces_literals_across_dependent_projects_and_lists_every_site()
    {
        using var project = Fixture();
        var (workspace, solution) = project.Build();
        using (workspace)
        {
            var writer = new CapturingSolutionChangeWriter();

            var execution = (await Operation(workspace, solution, writer)
                .ExecuteAsync(new ReplaceWithConstantRequest(Constant, DryRun: false))).Unwrap();

            execution.Status.ShouldBe(MutationExecutionStatus.Applied);
            var result = execution.Value!;
            result.Constant.ShouldBe(Constant);
            result.Value.ShouldBe("pPr");
            result.ReplacedCount.ShouldBe(3);
            result.Replaced.Select(s => (Path.GetFileName(s.File), s.MemberName)).ToArray()
                .ShouldBe([("WordXml.cs", "Same"), ("Reader.cs", "First"), ("Reader.cs", "Second")], ignoreOrder: true);
            result.Replaced.Single(s => s.MemberName == "First").Text.ShouldBe("public string First() => \"pPr\";");
            result.Replaced.Single(s => s.MemberName == "First").Line.ShouldBe(7);
            result.Skipped.ShouldHaveSingleItem().Reason.ShouldBe(ConstantReplacementService.ConstDeclarationReason);

            var wordXml = await TestSolutionDocuments.GetTextAsync(writer.NewSolution!, "WordXml.cs");
            wordXml.ShouldContain("public const string ParagraphProperties = \"pPr\";");
            wordXml.ShouldContain("public static string Same() => ParagraphProperties;");
            wordXml.ShouldContain("public static string Other() => \"rPr\";");

            var reader = await TestSolutionDocuments.GetTextAsync(writer.NewSolution!, "Reader.cs");
            reader.ShouldContain("using Lib;");
            reader.ShouldContain("public string First() => WordXml.ParagraphProperties;");
            reader.ShouldContain("public string Second() => WordXml.ParagraphProperties;");
            reader.ShouldContain("private const string Alias = \"pPr\";");

            var unrelated = await TestSolutionDocuments.GetTextAsync(writer.NewSolution!, "Elsewhere.cs");
            unrelated.ShouldContain("public string Value() => \"pPr\";");
        }
    }

    [Fact]
    public async Task excluded_sites_and_sites_outside_the_paths_are_left_alone()
    {
        using var project = Fixture();
        var (workspace, solution) = project.Build();
        using (workspace)
        {
            var writer = new CapturingSolutionChangeWriter();

            var result = (await Operation(workspace, solution, writer).ExecuteAsync(new ReplaceWithConstantRequest(
                Constant,
                Paths: ["App"],
                Excludes: ["App/Reader.cs:8"],
                DryRun: false))).Unwrap().Value!;

            result.Replaced.ShouldHaveSingleItem().MemberName.ShouldBe("First");
            result.Skipped.ShouldContain(s => s.Line == 8 && s.Reason == ConstantReplacementService.ExcludedReason);
            var reader = await TestSolutionDocuments.GetTextAsync(writer.NewSolution!, "Reader.cs");
            reader.ShouldContain("public string First() => WordXml.ParagraphProperties;");
            reader.ShouldContain("public string Second() => \"pPr\";");
            var wordXml = await TestSolutionDocuments.GetTextAsync(writer.NewSolution!, "WordXml.cs");
            wordXml.ShouldContain("public static string Same() => \"pPr\";");
        }
    }

    [Fact]
    public async Task a_constant_the_site_cannot_see_is_reported_not_used()
    {
        using var project = Fixture();
        var (workspace, solution) = project.Build();
        using (workspace)
        {
            var writer = new CapturingSolutionChangeWriter();

            var execution = (await Operation(workspace, solution, writer).ExecuteAsync(new ReplaceWithConstantRequest(
                "Lib.WordXml.Hidden",
                DryRun: false))).Unwrap();

            execution.Status.ShouldBe(MutationExecutionStatus.NoOp);
            writer.NewSolution.ShouldBeNull();
            var result = execution.Value!;
            result.Replaced.ShouldBeEmpty();
            result.Skipped.ShouldHaveSingleItem().Reason.ShouldBe(ConstantReplacementService.InaccessibleReason);
        }
    }

    [Fact]
    public async Task a_dry_run_lists_the_sites_without_writing()
    {
        using var project = Fixture();
        var (workspace, solution) = project.Build();
        using (workspace)
        {
            var writer = new CapturingSolutionChangeWriter();

            var execution = (await Operation(workspace, solution, writer)
                .ExecuteAsync(new ReplaceWithConstantRequest("WordXml.ParagraphProperties"))).Unwrap();

            execution.Status.ShouldBe(MutationExecutionStatus.DryRun);
            execution.Value!.ReplacedCount.ShouldBe(3);
            writer.NewSolution.ShouldBeNull();
        }
    }

    [Theory]
    [InlineData("Lib.WordXml.Missing", "No field named")]
    [InlineData("Lib.Settings.Mutable", "is not a const string")]
    [InlineData("Name", "names more than one field")]
    public async Task rejects_a_name_that_is_not_one_const_string(string constant, string message)
    {
        using var project = new AdhocProjectBuilder()
            .AddSource("WordXml.cs", WordXmlSource)
            .AddSource("Settings.cs", """
                                      namespace Lib;

                                      public static class Settings
                                      {
                                          public static string Mutable = "pPr";
                                      }

                                      public static class First { public const string Name = "a"; }
                                      public static class Second { public const string Name = "b"; }
                                      """);
        var (workspace, solution) = project.Build();
        using (workspace)
        {
            var result = await Operation(workspace, solution, new CapturingSolutionChangeWriter())
                .ExecuteAsync(new ReplaceWithConstantRequest(constant));

            result.IsErr.ShouldBeTrue();
            result.Match(_ => string.Empty, error => error.Message).ShouldContain(message, Case.Sensitive);
        }
    }

    private static AdhocProjectBuilder Fixture()
    {
        var builder = new AdhocProjectBuilder("Lib").AddSource("WordXml.cs", WordXmlSource);
        builder.AddProject("App").ReferenceProject("Lib").AddSource("Reader.cs", ReaderSource);
        builder.AddProject("Unrelated").AddSource("Elsewhere.cs", UnrelatedSource);
        return builder;
    }

    private static ReplaceWithConstantOperation Operation(
        Workspace workspace,
        Solution solution,
        CapturingSolutionChangeWriter writer) =>
        new(new FixedWorkspaceSessionFactory(workspace, solution), new ConstantReplacementService(), writer);

    private sealed class FixedWorkspaceSessionFactory(
        Workspace workspace,
        Solution solution) : IWorkspaceSessionFactory
    {
        public Task<Solution> GetSolutionAsync(string? solutionPath) => Task.FromResult(solution);

        public Task<(Workspace Workspace, Solution Solution)> LoadWorkspaceAsync(string? solutionPath) =>
            Task.FromResult((workspace, solution));
    }
}
