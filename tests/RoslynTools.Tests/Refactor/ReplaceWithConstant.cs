using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;
using RoslynTools.Core;
using RoslynTools.Services;
using Shouldly;

namespace RoslynTools.Tests.Refactor;

public sealed class ReplaceWithConstant
{
    private const string Constant = "Lib.WordXml.ParagraphProperties";
    private const string StaleToken = "0000000000000000";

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

            var execution = await ApplyAsync(workspace, solution, writer, new ReplaceWithConstantRequest(Constant));

            execution.Status.ShouldBe(MutationExecutionStatus.Applied);
            var result = execution.Value!;
            result.Constant.ShouldBe(Constant);
            result.Value.ShouldBe("pPr");
            result.ReplacedCount.ShouldBe(3);
            result.WorkspaceLoadFailures.ShouldBeEmpty();
            result.Replaced.Select(s => (Path.GetFileName(s.File), s.MemberName)).ToArray()
                .ShouldBe([("WordXml.cs", "Same"), ("Reader.cs", "First"), ("Reader.cs", "Second")], ignoreOrder: true);
            var first = result.Replaced.Single(s => s.MemberName == "First");
            first.Text.ShouldBe("public string First() => \"pPr\";");
            first.Line.ShouldBe(7);
            first.Id.ShouldEndWith("/App/Reader.cs:Reader.First#1");
            first.FullyQualified.ShouldBeFalse();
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
    public async Task excluded_ids_and_sites_outside_the_paths_are_left_alone()
    {
        using var project = Fixture();
        var (workspace, solution) = project.Build();
        using (workspace)
        {
            var second = (await DryRunAsync(workspace, solution, new ReplaceWithConstantRequest(Constant)))
                .Replaced.Single(s => s.MemberName == "Second").Id;
            var writer = new CapturingSolutionChangeWriter();

            var result = (await ApplyAsync(workspace, solution, writer, new ReplaceWithConstantRequest(
                Constant,
                Paths: ["App"],
                Excludes: [second]))).Value!;

            result.Replaced.ShouldHaveSingleItem().MemberName.ShouldBe("First");
            result.Skipped.ShouldContain(s => s.Id == second && s.Reason == ConstantReplacementService.ExcludedReason);
            var reader = await TestSolutionDocuments.GetTextAsync(writer.NewSolution!, "Reader.cs");
            reader.ShouldContain("public string First() => WordXml.ParagraphProperties;");
            reader.ShouldContain("public string Second() => \"pPr\";");
            var wordXml = await TestSolutionDocuments.GetTextAsync(writer.NewSolution!, "WordXml.cs");
            wordXml.ShouldContain("public static string Same() => \"pPr\";");
        }
    }

    [Fact]
    public async Task included_ids_are_the_only_sites_replaced()
    {
        using var project = Fixture();
        var (workspace, solution) = project.Build();
        using (workspace)
        {
            var first = (await DryRunAsync(workspace, solution, new ReplaceWithConstantRequest(Constant)))
                .Replaced.Single(s => s.MemberName == "First").Id;
            var writer = new CapturingSolutionChangeWriter();

            var result = (await ApplyAsync(workspace, solution, writer,
                new ReplaceWithConstantRequest(Constant, Includes: [first]))).Value!;

            result.Replaced.ShouldHaveSingleItem().Id.ShouldBe(first);
            result.Skipped.Count(s => s.Reason == ConstantReplacementService.NotIncludedReason).ShouldBe(2);
            var reader = await TestSolutionDocuments.GetTextAsync(writer.NewSolution!, "Reader.cs");
            reader.ShouldContain("public string Second() => \"pPr\";");
        }
    }

    [Fact]
    public async Task an_unknown_id_is_refused()
    {
        using var project = Fixture();
        var (workspace, solution) = project.Build();
        using (workspace)
        {
            var result = await Operation(workspace, solution, new CapturingSolutionChangeWriter())
                .ExecuteAsync(new ReplaceWithConstantRequest(Constant, Includes: ["App/Reader.cs:Reader.Gone#1"]));

            ErrorMessage(result).ShouldContain("No candidate has the id", Case.Sensitive);
        }
    }

    [Fact]
    public async Task applying_needs_the_review_token_and_refuses_a_stale_one()
    {
        using var project = Fixture();
        var (workspace, solution) = project.Build();
        using (workspace)
        {
            var writer = new CapturingSolutionChangeWriter();
            var operation = Operation(workspace, solution, writer);

            ErrorMessage(await operation.ExecuteAsync(new ReplaceWithConstantRequest(Constant, DryRun: false)))
                .ShouldContain("needs --reviewed", Case.Sensitive);
            ErrorMessage(await operation.ExecuteAsync(
                    new ReplaceWithConstantRequest(Constant, Reviewed: StaleToken, DryRun: false)))
                .ShouldContain("changed since the review", Case.Sensitive);
            writer.NewSolution.ShouldBeNull();
        }
    }

    [Fact]
    public async Task the_review_token_survives_a_line_move_but_not_a_new_candidate()
    {
        using var project = Fixture();
        var (workspace, solution) = project.Build();
        using (workspace)
        {
            var token = (await DryRunAsync(workspace, solution, new ReplaceWithConstantRequest(Constant))).ReviewToken;
            var reader = solution.Projects.SelectMany(p => p.Documents).Single(d => d.Name == "Reader.cs");
            var text = (await reader.GetTextAsync()).ToString();

            var moved = solution.WithDocumentText(reader.Id, SourceText.From("// a new first line\n" + text));
            var added = solution.WithDocumentText(reader.Id, SourceText.From(
                text.Replace("public string Hidden()", "public string Third() => \"pPr\";\n    public string Hidden()", StringComparison.Ordinal)));

            (await DryRunAsync(workspace, moved, new ReplaceWithConstantRequest(Constant))).ReviewToken.ShouldBe(token);
            (await DryRunAsync(workspace, added, new ReplaceWithConstantRequest(Constant))).ReviewToken.ShouldNotBe(token);
        }
    }

    [Fact]
    public async Task names_the_constant_in_full_where_a_using_would_make_another_name_ambiguous()
    {
        var builder = new AdhocProjectBuilder("Lib")
            .AddSource("WordXml.cs", WordXmlSource)
            .AddSource("Helper.cs", "namespace Lib;\n\npublic class Helper { }\n");
        builder.AddProject("App").ReferenceProject("Lib")
            .AddSource("Helper.cs", "namespace Other;\n\npublic class Helper { }\n")
            .AddSource("Reader.cs", """
                                    using Other;

                                    namespace App;

                                    public class Reader
                                    {
                                        public Helper? Help;

                                        public string First() => "pPr";
                                    }
                                    """);
        using var project = builder;
        var (workspace, solution) = project.Build();
        using (workspace)
        {
            var writer = new CapturingSolutionChangeWriter();

            var result = (await ApplyAsync(workspace, solution, writer, new ReplaceWithConstantRequest(
                Constant, Paths: ["App"]))).Value!;

            result.Replaced.ShouldHaveSingleItem().FullyQualified.ShouldBeTrue();
            var reader = await TestSolutionDocuments.GetTextAsync(writer.NewSolution!, "Reader.cs");
            reader.ShouldNotContain("using Lib;");
            reader.ShouldContain("public string First() => Lib.WordXml.ParagraphProperties;");
            var model = await writer.NewSolution!.Projects.Single(p => p.Name == "App").Documents
                .Single(d => d.Name == "Reader.cs").GetSemanticModelAsync();
            model!.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).ShouldBeEmpty();
        }
    }

    [Fact]
    public async Task a_file_compiled_by_two_projects_is_rewritten_once()
    {
        using var project = Fixture();
        project.AddProject("App2").ReferenceProject("Lib").AddSource("Placeholder.cs", "namespace App2;\n");
        var (workspace, solution) = project.Build();
        using (workspace)
        {
            var reader = solution.Projects.SelectMany(p => p.Documents).Single(d => d.Name == "Reader.cs");
            var app2 = solution.Projects.Single(p => p.Name == "App2");
            solution = solution.AddDocument(
                DocumentId.CreateNewId(app2.Id), "Reader.cs", await reader.GetTextAsync(), filePath: reader.FilePath);
            var writer = new CapturingSolutionChangeWriter();

            var result = (await ApplyAsync(workspace, solution, writer, new ReplaceWithConstantRequest(
                Constant, Paths: ["App"]))).Value!;

            result.Replaced.Select(s => s.MemberName).ShouldBe(["First", "Second"], ignoreOrder: true);
            var changed = writer.NewSolution!.GetChanges(solution).GetProjectChanges()
                .SelectMany(p => p.GetChangedDocuments()).ToList();
            changed.ShouldHaveSingleItem();
            var rewritten = (await writer.NewSolution!.GetDocument(changed[0])!.GetTextAsync()).ToString();
            rewritten.ShouldContain("public string First() => WordXml.ParagraphProperties;");
            rewritten.ShouldContain("public string Second() => WordXml.ParagraphProperties;");
        }
    }

    [Fact]
    public async Task a_file_also_compiled_by_a_project_that_cannot_see_the_constant_is_left_alone()
    {
        using var project = Fixture();
        var (workspace, solution) = project.Build();
        using (workspace)
        {
            var reader = solution.Projects.SelectMany(p => p.Documents).Single(d => d.Name == "Reader.cs");
            var unrelated = solution.Projects.Single(p => p.Name == "Unrelated");
            solution = solution.AddDocument(
                DocumentId.CreateNewId(unrelated.Id), "Reader.cs", await reader.GetTextAsync(), filePath: reader.FilePath);

            var result = await DryRunAsync(workspace, solution, new ReplaceWithConstantRequest(Constant, Paths: ["App"]));

            result.Replaced.ShouldBeEmpty();
            result.Skipped.Where(s => s.Reason == ConstantReplacementService.UnreferencedProjectReason)
                .Select(s => s.Line).ShouldBe([7, 8], ignoreOrder: true);
        }
    }

    [Fact]
    public async Task interpolated_strings_and_static_readonly_fields_are_reported_not_replaced()
    {
        var builder = new AdhocProjectBuilder("Lib").AddSource("WordXml.cs", WordXmlSource);
        builder.AddProject("App").ReferenceProject("Lib").AddSource("Reader.cs", """
                                                                                namespace App;

                                                                                public class Reader
                                                                                {
                                                                                    private static readonly string Cached = "pPr";

                                                                                    public string Tag(int n) => $"pPr{n}";
                                                                                }
                                                                                """);
        using var project = builder;
        var (workspace, solution) = project.Build();
        using (workspace)
        {
            var result = await DryRunAsync(workspace, solution, new ReplaceWithConstantRequest(Constant, Paths: ["App"]));

            result.Replaced.ShouldBeEmpty();
            result.Skipped.Select(s => (s.Line, s.Reason)).ShouldBe(
                [(5, ConstantReplacementService.StaticReadonlyReason), (7, ConstantReplacementService.InterpolatedReason)],
                ignoreOrder: true);
        }
    }

    [Fact]
    public async Task a_partly_loaded_workspace_is_reported_and_not_applied_unless_allowed()
    {
        using var project = Fixture();
        var (workspace, solution) = project.Build();
        using (workspace)
        {
            WorkspaceDiagnosticRegistry.Record(workspace,
                new WorkspaceDiagnostic(WorkspaceDiagnosticKind.Failure, "Broken.csproj could not be loaded"));
            var dryRun = await DryRunAsync(workspace, solution, new ReplaceWithConstantRequest(Constant));
            dryRun.WorkspaceLoadFailures.ShouldHaveSingleItem().ShouldContain("Broken.csproj");
            var writer = new CapturingSolutionChangeWriter();
            var operation = Operation(workspace, solution, writer);

            ErrorMessage(await operation.ExecuteAsync(
                    new ReplaceWithConstantRequest(Constant, Reviewed: dryRun.ReviewToken, DryRun: false)))
                .ShouldContain("--allow-partial", Case.Sensitive);
            (await operation.ExecuteAsync(new ReplaceWithConstantRequest(
                    Constant, Reviewed: dryRun.ReviewToken, AllowPartial: true, DryRun: false)))
                .Unwrap().Status.ShouldBe(MutationExecutionStatus.Applied);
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

            var execution = await ApplyAsync(workspace, solution, writer, new ReplaceWithConstantRequest("Lib.WordXml.Hidden"));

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
            execution.Value.ReviewToken.ShouldNotBeNullOrWhiteSpace();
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

            ErrorMessage(result).ShouldContain(message, Case.Sensitive);
        }
    }

    private static AdhocProjectBuilder Fixture()
    {
        var builder = new AdhocProjectBuilder("Lib").AddSource("WordXml.cs", WordXmlSource);
        builder.AddProject("App").ReferenceProject("Lib").AddSource("Reader.cs", ReaderSource);
        builder.AddProject("Unrelated").AddSource("Elsewhere.cs", UnrelatedSource);
        return builder;
    }

    private static async Task<ReplaceWithConstantResult> DryRunAsync(
        Workspace workspace,
        Solution solution,
        ReplaceWithConstantRequest request) =>
        (await Operation(workspace, solution, new CapturingSolutionChangeWriter())
            .ExecuteAsync(request with { DryRun = true })).Unwrap().Value!;

    /// <summary>Reviews with a dry run, then applies with that review's token, as a person would.</summary>
    private static async Task<MutationExecutionResult<ReplaceWithConstantResult>> ApplyAsync(
        Workspace workspace,
        Solution solution,
        CapturingSolutionChangeWriter writer,
        ReplaceWithConstantRequest request)
    {
        var token = (await DryRunAsync(workspace, solution, request)).ReviewToken;
        return (await Operation(workspace, solution, writer)
            .ExecuteAsync(request with { Reviewed = token, DryRun = false })).Unwrap();
    }

    private static string ErrorMessage(Result<MutationExecutionResult<ReplaceWithConstantResult>, RtError> result)
    {
        result.IsErr.ShouldBeTrue();
        return result.Match(_ => string.Empty, error => error.Message);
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
