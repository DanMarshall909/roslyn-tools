using System.Globalization;
using Microsoft.CodeAnalysis;
using RoslynTools.Core;
using RoslynTools.Services;
using Shouldly;

namespace RoslynTools.Tests.Infrastructure;

/// <summary>
///     A warning about a known vulnerability in a package says nothing about what a build compiles. It is
///     shown, and the workspace stays complete. Every other message of the restore still makes it partial.
/// </summary>
public class NuGetAuditWarnings
{
    private const string High = "NU1903";
    private const string Vulnerable =
        "Package 'Sample.Build' 1.0.0 has a known high severity vulnerability, https://example.test/advisory";

    static NuGetAuditWarnings()
    {
        MsBuildFixture.Ensure();
    }

    [Theory]
    [InlineData("NU1901")]
    [InlineData("NU1902")]
    [InlineData(High)]
    [InlineData("NU1904")]
    public async Task a_vulnerable_package_is_shown_and_the_workspace_is_complete(string code)
    {
        using var project = await CreateAsync();
        await project.AddRestoreMessageAsync(code, Vulnerable);

        var loaded = await project.LoadAsync();

        loaded.Completeness.State.ShouldBe(WorkspaceCompletenessState.Complete, Reasons(loaded));
        var shown = loaded.Completeness.ToResultDiagnostics().Single(diagnostic => diagnostic.Code == code);
        shown.Severity.ShouldBe(nameof(DiagnosticSeverity.Warning));
        shown.Message.ShouldBe(Vulnerable);
        shown.Context.ShouldNotBeNull()["projectPath"].ShouldBe(project.ProjectPath);
    }

    [Fact]
    public async Task a_vulnerable_package_is_recognised_when_the_messages_are_translated()
    {
        using var project = await CreateAsync();
        await project.AddRestoreMessageAsync(High, Vulnerable);
        var original = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("de-DE");
            var loaded = await project.LoadAsync();
            loaded.Completeness.State.ShouldBe(WorkspaceCompletenessState.Complete, Reasons(loaded));
        }
        finally
        {
            CultureInfo.CurrentUICulture = original;
        }
    }

    [Theory]
    [InlineData(High, "Warning As Error: " + Vulnerable, "Error")]
    [InlineData(High, Vulnerable, "Error")]
    [InlineData("NU1900", "The vulnerability data could not be read.", "Warning")]
    [InlineData("NU1905", "The audit source has no vulnerability data.", "Warning")]
    [InlineData("NU1603", "Another version of the package was used.", "Warning")]
    [InlineData("NU1701", "The package was restored for another framework.", "Warning")]
    public async Task another_message_of_the_restore_is_partial(string code, string message, string level)
    {
        using var project = await CreateAsync();
        await project.AddRestoreMessageAsync(code, message, level);

        (await project.LoadAsync()).Completeness.State.ShouldBe(WorkspaceCompletenessState.Partial);
    }

    [Theory]
    [InlineData("NU1603", "Another version of the package was used.")]
    [InlineData("NU1603", Vulnerable)]
    [InlineData("NU1603", "PACKAGE 'Sample.Build' 1.0.0 has a known high severity vulnerability, https://example.test/advisory")]
    public async Task another_message_beside_a_vulnerable_package_is_partial(string code, string message)
    {
        using var project = await CreateAsync();
        await project.AddRestoreMessageAsync(High, Vulnerable);
        await project.AddRestoreMessageAsync(code, message);

        (await project.LoadAsync()).Completeness.State.ShouldBe(WorkspaceCompletenessState.Partial);
    }

    [Theory]
    [InlineData("", Vulnerable, true)]
    [InlineData("", "Package 'Other' 1.0.0 has a known high severity vulnerability", false)]
    [InlineData("", "Something else. " + Vulnerable, false)]
    [InlineData(".other", Vulnerable, false)]
    public async Task a_failure_counts_as_an_audit_warning_only_when_the_restore_of_that_project_recorded_it(
        string pathSuffix, string message, bool complete)
    {
        using var project = await CreateAsync();
        await project.AddRestoreMessageAsync(High, Vulnerable);
        using var trust = RepositoryTrustContext.UseExplicitTrust(project.RootDir);
        var (workspace, solution) = await WorkspaceLoader.LoadAsync(project.SolutionPath);
        using (workspace)
        {
            WorkspaceDiagnosticRegistry.Record(workspace, new WorkspaceDiagnostic(
                WorkspaceDiagnosticKind.Failure,
                $"Msbuild failed when processing the file '{project.ProjectPath}{pathSuffix}' with message: {message}"));

            (await WorkspaceCompleteness.AssessSemanticAsync(solution, default)).State
                .ShouldBe(complete ? WorkspaceCompletenessState.Complete : WorkspaceCompletenessState.Partial);
            WorkspaceDiagnosticRegistry.Get(workspace)
                .Any(diagnostic => diagnostic.Kind == WorkspaceDiagnosticKind.Failure)
                .ShouldBe(!complete);
        }
    }

    // The build then fails, whatever the last restore recorded.
    [Theory]
    [InlineData("<WarningsAsErrors>$(WarningsAsErrors);nu1903</WarningsAsErrors>", false)]
    [InlineData("<MSBuildWarningsAsErrors>NU1901, NU1903</MSBuildWarningsAsErrors>", false)]
    [InlineData("<TreatWarningsAsErrors>true</TreatWarningsAsErrors>", false)]
    [InlineData("<MSBuildTreatWarningsAsErrors>true</MSBuildTreatWarningsAsErrors>", false)]
    [InlineData("<TreatWarningsAsErrors>true</TreatWarningsAsErrors><WarningsNotAsErrors>NU1603</WarningsNotAsErrors>", false)]
    [InlineData("<TreatWarningsAsErrors>true</TreatWarningsAsErrors><WarningsNotAsErrors>NU1903</WarningsNotAsErrors>", true)]
    [InlineData("<WarningsAsErrors>$(WarningsAsErrors);NU1904</WarningsAsErrors>", true)]
    public async Task a_warning_that_the_project_makes_an_error_is_partial(string properties, bool complete)
    {
        using var project = await CreateAsync($"<PropertyGroup>{properties}</PropertyGroup>");
        await project.AddRestoreMessageAsync(High, Vulnerable);

        var loaded = await project.LoadAsync();

        loaded.Completeness.State.ShouldBe(
            complete ? WorkspaceCompletenessState.Complete : WorkspaceCompletenessState.Partial, Reasons(loaded));
    }

    [Theory]
    [InlineData(High, Vulnerable, true)]
    [InlineData("NU1603", "Another version of the package was used.", false)]
    public async Task a_continuous_integration_check_runs_when_only_a_vulnerable_package_is_reported(
        string code, string message, bool runs)
    {
        using var project = await CreateAsync();
        await File.WriteAllTextAsync(Path.Combine(project.ProjectDirectory, "Sample.cs"), "public class Sample;");
        await project.AddRestoreMessageAsync(code, message);
        const string policy = "ci.json";
        await File.WriteAllTextAsync(Path.Combine(project.RootDir, policy),
            """{"version":1,"rules":[{"id":"maintainability.complexity","maxCyclomatic":10}]}""");
        using var trust = RepositoryTrustContext.UseExplicitTrust(project.RootDir);
        using var loader = new WorkspaceLoader();

        var result = await new CiCheckOperation(loader).ExecuteAsync(new CiCheckRequest(project.SolutionPath, policy));

        result.Match(_ => "", error => error.Message)
            .ShouldBe(runs ? "" : "CI checks require a complete workspace. Resolve the MSBuild workspace failures and retry with --show-workspace-warnings.");
    }

    [Fact]
    public async Task replacing_literals_shows_a_vulnerable_package_and_does_not_count_it_as_a_load_failure()
    {
        using var project = await CreateAsync();
        await File.WriteAllTextAsync(Path.Combine(project.ProjectDirectory, "Sample.cs"),
            "public class Sample { public const string Name = \"name\"; public string Text() => \"name\"; }");
        await project.AddRestoreMessageAsync(High, Vulnerable);
        using var trust = RepositoryTrustContext.UseExplicitTrust(project.RootDir);
        using var loader = new WorkspaceLoader();

        var result = (await new ReplaceWithConstantOperation(
                loader, new ConstantReplacementService(), new CapturingSolutionChangeWriter())
            .ExecuteAsync(new ReplaceWithConstantRequest("Sample.Name", project.SolutionPath, DryRun: true))).Unwrap();

        result.Value.ShouldNotBeNull().WorkspaceLoadFailures.ShouldBeEmpty();
        var shown = result.Diagnostics.ShouldHaveSingleItem();
        shown.Severity.ShouldBe(MutationDiagnosticSeverity.Warning);
        shown.Code.ShouldBe(High);
        shown.Message.ShouldBe(Vulnerable);
    }

    private static Task<RestoredPackageProject> CreateAsync(string projectXml = "") =>
        RestoredPackageProject.CreateAsync(projectXml: projectXml, hasBuildFiles: false);

    private static string Reasons(WorkspaceLoadResult loaded) => string.Join(" | ", loaded.Completeness.Diagnostics);
}
