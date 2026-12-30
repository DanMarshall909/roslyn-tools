using System.Text.Json;
using Microsoft.Build.Evaluation;
using RoslynTools.Core;
using Shouldly;

namespace RoslynTools.Tests.Infrastructure;

/// <summary>
///     Loads projects whose packages add no build files, so that the workspace may be reused. It may
///     be complete only when a real build would compile the same thing.
/// </summary>
public class RealBuildDifferences
{
    private const string InputSetId = "workspace:input-set";
    private const string Defines = "<DefineConstants>$(DefineConstants);REAL_BUILD</DefineConstants>";

    static RealBuildDifferences()
    {
        MsBuildFixture.Ensure();
    }

    [Theory]
    [InlineData("")]
    [InlineData("<PropertyGroup><RepositoryFolder>$(SolutionDir)</RepositoryFolder></PropertyGroup>")]
    [InlineData("<PropertyGroup><Configuration Condition=\"'$(Configuration)' == ''\">Debug</Configuration><Platform Condition=\"'$(Platform)' == ''\">AnyCPU</Platform></PropertyGroup>")]
    [InlineData("<PropertyGroup Condition=\"'$(Configuration)|$(Platform)' == 'Debug|AnyCPU'\">" + Defines + "</PropertyGroup>")]
    [InlineData("<Target Name=\"AfterBuild\"><PropertyGroup><SampleNote>text</SampleNote></PropertyGroup></Target>")]
    [InlineData("<ItemGroup><ProjectReference Include=\"../Lib/Lib.csproj\" OutputItemType=\"Analyzer\" ReferenceOutputAssembly=\"false\" SetTargetFramework=\"TargetFramework=netstandard2.0\" /></ItemGroup>")]
    [InlineData("<ItemGroup><None Include=\"Marker.cs\" Link=\"tools/Marker.cs\" CopyToOutputDirectory=\"Always\" /></ItemGroup>")]
    [InlineData("<ItemGroup><Compile Remove=\"obj/old/**\" /></ItemGroup>")]
    [InlineData("<Choose><When Condition=\"'$(OS)' == 'Sample'\"><PropertyGroup><SampleNote>one</SampleNote></PropertyGroup></When><Otherwise><PropertyGroup><SampleNote>two</SampleNote></PropertyGroup></Otherwise></Choose>")]
    public async Task an_ordinary_project_has_no_difference(string projectXml)
    {
        using var project = await CreateAsync(projectXml);

        var loaded = await project.LoadAsync();

        ShouldHaveNoDifference(loaded);
    }

    [Fact]
    public async Task a_plain_project_is_complete()
    {
        using var project = await CreateAsync();

        var loaded = await project.LoadAsync();

        loaded.Completeness.State.ShouldBe(WorkspaceCompletenessState.Complete, InputSet(loaded).Detail);
    }

    [Theory]
    [InlineData("<PropertyGroup><DefineConstants Condition=\"'$(SolutionName)' != ''\">$(DefineConstants);REAL_BUILD</DefineConstants></PropertyGroup>", "'DefineConstants'")]
    [InlineData("<PropertyGroup Condition=\"'$(DesignTimeBuild)' != 'true'\">" + Defines + "</PropertyGroup>", "'DefineConstants'")]
    [InlineData("<PropertyGroup Condition=\"'$(EnableSourceLink)' == 'true'\">" + Defines + "</PropertyGroup>", "'DefineConstants'")]
    [InlineData("<PropertyGroup Condition=\"'$(BuildingSolutionFile)' == 'true'\"><LangVersion>8.0</LangVersion></PropertyGroup>", "'LangVersion'")]
    [InlineData("<ItemGroup Condition=\"'$(DesignTimeBuild)' == 'true'\"><Compile Remove=\"Marker.cs\" /></ItemGroup>", "'Compile'")]
    [InlineData("<ItemGroup><Compile Update=\"Marker.cs\"><Visible Condition=\"'$(DesignTimeBuild)' == 'true'\">false</Visible></Compile></ItemGroup>", "'Compile'")]
    [InlineData("<ItemGroup Condition=\"'$(ProvideCommandLineArgs)' != 'true'\"><Using Include=\"System.Text\" /></ItemGroup>", "'Using'")]
    [InlineData("<ItemDefinitionGroup><Compile><SampleMode>$(DesignTimeBuild)</SampleMode></Compile></ItemDefinitionGroup>", "'Compile'")]
    public async Task a_project_file_that_can_tell_a_real_build_from_a_load_is_partial(string projectXml, string named)
    {
        using var project = await CreateAsync(projectXml);

        var loaded = await project.LoadAsync();

        ShouldBePartialBecauseOf(loaded, project.ProjectPath);
        InputSet(loaded).Detail!.ShouldContain(named);
    }

    [Fact]
    public async Task a_build_file_that_only_a_real_build_imports_is_partial()
    {
        using var project = await CreateAsync("<Import Project=\"real.props\" Condition=\"'$(SolutionPath)' != '*Undefined*' AND '$(SolutionPath)' != ''\" />");
        await File.WriteAllTextAsync(Path.Combine(project.ProjectDirectory, "real.props"), "<Project />");

        var loaded = await project.LoadAsync();

        ShouldBePartialBecauseOf(loaded, project.ProjectPath);
    }

    // The property belongs to the outer build, which decides the target frameworks.
    [Fact]
    public async Task a_target_framework_that_only_a_real_build_adds_is_partial()
    {
        using var project = await CreateAsync();
        await ReplaceAsync(project.ProjectPath,
            "<TargetFramework>net10.0</TargetFramework>",
            "<TargetFrameworks>net10.0</TargetFrameworks><TargetFrameworks Condition=\"'$(BuildingSolutionFile)' == 'true'\">net10.0;netstandard2.0</TargetFrameworks>");

        var loaded = await project.LoadAsync();

        ShouldBePartialBecauseOf(loaded, project.ProjectPath);
    }

    [Fact]
    public async Task a_setting_for_the_debug_configuration_in_a_shared_build_file_is_loaded()
    {
        using var project = await CreateAsync();
        await File.WriteAllTextAsync(Path.Combine(project.RootDir, "Directory.Build.props"),
            "<Project><PropertyGroup Condition=\"'$(Configuration)|$(Platform)' == 'Debug|AnyCPU'\">" + Defines + "</PropertyGroup></Project>");

        var loaded = await project.LoadAsync();

        loaded.Completeness.State.ShouldBe(WorkspaceCompletenessState.Complete, InputSet(loaded).Detail);
        loaded.Solution.Projects.Single().ParseOptions!.PreprocessorSymbolNames.ShouldContain("REAL_BUILD");
    }

    [Fact]
    public async Task the_platform_that_the_solution_gives_its_projects_is_loaded()
    {
        using var project = await CreateAsync();
        await ReplaceAsync(project.SolutionPath,
            "Debug|Any CPU.ActiveCfg = Debug|Any CPU", "Debug|Any CPU.ActiveCfg = Debug|x64");
        await File.WriteAllTextAsync(Path.Combine(project.RootDir, "Directory.Build.props"),
            "<Project><PropertyGroup Condition=\"'$(Platform)' == 'x64'\">" + Defines + "</PropertyGroup></Project>");

        var loaded = await project.LoadAsync();

        loaded.Completeness.State.ShouldBe(WorkspaceCompletenessState.Complete, InputSet(loaded).Detail);
        loaded.Solution.Projects.Single().ParseOptions!.PreprocessorSymbolNames.ShouldContain("REAL_BUILD");
    }

    // MSBuild gives a project that the solution does not list no configuration.
    [Fact]
    public void a_default_that_sets_what_a_load_passes_is_no_difference()
    {
        using var files = new WorkspaceLoaderTestProject();
        var path = Path.Combine(files.RootDir, "Lib.proj");
        File.WriteAllText(path,
            "<Project><PropertyGroup><Configuration Condition=\"'$(Configuration)' == ''\">Debug</Configuration></PropertyGroup></Project>");
        using var collection = new ProjectCollection();
        var real = collection.LoadProject(path, new Dictionary<string, string>(), null);

        Differences("Debug").ShouldBeEmpty();
        Differences("Release").ShouldNotBeEmpty();

        IEnumerable<(string, string)> Differences(string configuration) => EvaluationComparison.Differences(
            real,
            collection.LoadProject(path, new Dictionary<string, string> { ["Configuration"] = configuration }, null),
            _ => false);
    }

    [Theory]
    [InlineData("Version=\"1.0.0\"", true)]
    [InlineData("Version=\"2.0.0\"", false)]
    public async Task a_package_declared_twice_must_match_the_restore(string version, bool same)
    {
        using var project = await CreateAsync(
            $"<ItemGroup><PackageReference Include=\"Sample.Build\" {version} /></ItemGroup>");

        var loaded = await project.LoadAsync();

        if (same)
            ShouldHaveNoDifference(loaded);
        else
            ShouldBePartialBecauseOf(loaded, project.ProjectPath);
    }

    [Theory]
    [InlineData("GlobalPropertiesToRemove", "Configuration", true)]
    [InlineData("UndefineProperties", "Flavor;Platform", true)]
    [InlineData("GlobalPropertiesToRemove", "SolutionDir", true)]
    [InlineData("GlobalPropertiesToRemove", "TargetFramework;RuntimeIdentifier", false)]
    public async Task a_reference_is_partial_when_it_removes_what_a_solution_build_passes(
        string metadata, string names, bool partial)
    {
        using var project = await CreateAsync(
            $"<ItemGroup><ProjectReference Include=\"../Lib/Lib.csproj\" ReferenceOutputAssembly=\"false\" {metadata}=\"{names}\" /></ItemGroup>");

        var loaded = await project.LoadAsync();

        if (partial)
            ShouldBePartialBecauseOf(loaded, project.ProjectPath);
        else
            ShouldHaveNoDifference(loaded);
    }

    [Theory]
    [InlineData("<PropertyGroup><PostBuildEvent>generate</PostBuildEvent></PropertyGroup>")]
    [InlineData("<PropertyGroup><PreBuildEvent>generate</PreBuildEvent></PropertyGroup>")]
    [InlineData("<ItemGroup><ProjectReference Include=\"../Lib/Lib.csproj\" ReferenceOutputAssembly=\"false\" AdditionalProperties=\"Flavor=X\" /></ItemGroup>")]
    [InlineData("<ItemGroup><ProjectReference Include=\"../Lib/Lib.csproj\" ReferenceOutputAssembly=\"false\" Targets=\"Build;Generate\" /></ItemGroup>")]
    [InlineData("<ItemGroup><ProjectReference Include=\"../Lib/Lib.csproj\" ReferenceOutputAssembly=\"false\" SetTargetFramework=\"TargetFramework=net10.0;Flavor=X\" /></ItemGroup>")]
    [InlineData("<ItemDefinitionGroup><ProjectReference><Properties>Flavor=X</Properties></ProjectReference></ItemDefinitionGroup><ItemGroup><ProjectReference Include=\"../Lib/Lib.csproj\" ReferenceOutputAssembly=\"false\" /></ItemGroup>")]
    [InlineData("<Target Name=\"BeforeBuild\"><ItemGroup><Compile Include=\"../Extra.cs\" /></ItemGroup></Target>")]
    [InlineData("<Target Name=\"BeforeBuild\"><PropertyGroup>" + Defines + "</PropertyGroup></Target>")]
    [InlineData("<PropertyGroup Condition=\"!Exists('obj/sample.marker')\">" + Defines + "</PropertyGroup>")]
    [InlineData("<ItemGroup><Compile Include=\"obj/generated/*.cs\" /></ItemGroup>")]
    [InlineData("<ItemGroup><Compile Include=\"$(IntermediateOutputPath)generated/*.cs\" /></ItemGroup>")]
    public async Task a_known_cause_in_the_project_file_is_partial(string projectXml)
    {
        using var project = await CreateAsync(projectXml);

        var loaded = await project.LoadAsync();

        ShouldBePartialBecauseOf(loaded, project.ProjectPath);
    }

    // A project file names folders with a backslash on every operating system. The test process does
    // not start in the project's folder, as rt usually does not.
    [Theory]
    [InlineData("sub\\Lib\\Lib.csproj", true)]
    [InlineData("sub/Lib/Lib.csproj", true)]
    [InlineData("sub\\Other\\Other.csproj", false)]
    public void a_reference_to_a_project_in_a_folder_below_is_compared_with_the_restore(string include, bool matches)
    {
        using var files = new WorkspaceLoaderTestProject();
        var restoredReference = Path.Combine(files.RootDir, "sub", "Lib", "Lib.csproj");
        foreach (var name in new[] { "Lib", "Other" })
        {
            var folder = Directory.CreateDirectory(Path.Combine(files.RootDir, "sub", name)).FullName;
            File.WriteAllText(Path.Combine(folder, $"{name}.csproj"), "<Project />");
        }

        var path = Path.Combine(files.RootDir, "App.proj");
        File.WriteAllText(path,
            $"<Project><PropertyGroup><TargetFramework>{RestoredPackageProject.TargetFramework}</TargetFramework></PropertyGroup>"
            + $"<ItemGroup><ProjectReference Include=\"{include}\" /></ItemGroup></Project>");
        using var collection = new ProjectCollection();
        var restored = JsonSerializer.SerializeToElement(new
        {
            project = new
            {
                frameworks = new Dictionary<string, object>
                {
                    [RestoredPackageProject.TargetFramework] = new { targetAlias = RestoredPackageProject.TargetFramework }
                },
                restore = new
                {
                    frameworks = new Dictionary<string, object>
                    {
                        [RestoredPackageProject.TargetFramework] = new
                        {
                            projectReferences = new Dictionary<string, object>
                            {
                                [restoredReference] = new { projectPath = restoredReference }
                            }
                        }
                    }
                }
            }
        });

        RestoreResultAgreement.MatchesDeclarations(collection.LoadProject(path), restored).ShouldBe(matches);
    }

    [Theory]
    [InlineData("Version=\"1.0.0\"", "Version=\"[1.0.0,3.0.0)\"")]
    [InlineData("Version=\"1.0.0\"", "Version=\"1.0.0\" ExcludeAssets=\"compile\"")]
    public async Task a_package_reference_changed_since_the_restore_is_partial(string restored, string changed)
    {
        using var project = await CreateAsync();
        await ReplaceAsync(project.ProjectPath, restored, changed);

        var loaded = await project.LoadAsync();

        ShouldBePartialBecauseOf(loaded, project.ProjectPath);
    }

    [Fact]
    public async Task a_central_version_changed_since_the_restore_is_partial()
    {
        using var project = await RestoredPackageProject.CreateAsync(centralVersions: true, hasBuildFiles: false);
        await ReplaceAsync(project.CentralVersionsPath, "Version=\"1.0.0\"", "Version=\"2.0.0\"");

        var loaded = await project.LoadAsync();

        ShouldBePartialBecauseOf(loaded, project.ProjectPath);
    }

    [Fact]
    public async Task a_restored_build_file_that_nothing_imports_is_partial()
    {
        using var project = await RestoredPackageProject.CreateAsync();
        File.Delete(project.GeneratedPropsPath);
        File.Delete(Path.ChangeExtension(project.GeneratedPropsPath, ".targets"));

        var loaded = await project.LoadAsync();

        ShouldBePartialBecauseOf(loaded, project.PropsPath);
    }

    [Theory]
    [InlineData("Directory.Build.rsp", "-p:Extra=true", true)]
    [InlineData("MSBuild.rsp", "-p:Extra=true", true)]
    [InlineData("Directory.Build.rsp", "# comment\n-nologo\n/m:4 -v:minimal --tl:off -clp:Summary;NoItemAndPropertyList -nr:false -bl", false)]
    [InlineData("Directory.Build.rsp", "-nologo -t:Generate", true)]
    [InlineData("Directory.Build.rsp", "-verbosity:minimal \"-p:Extra=true\"", true)]
    public async Task a_response_file_is_partial_when_it_can_change_the_build(string name, string content, bool partial)
    {
        using var project = await CreateAsync();
        var path = Path.Combine(project.RootDir, name);
        await File.WriteAllTextAsync(path, content);

        var loaded = await project.LoadAsync();

        if (partial)
            ShouldBePartialBecauseOf(loaded, path);
        else
            loaded.Completeness.State.ShouldBe(WorkspaceCompletenessState.Complete, InputSet(loaded).Detail);
    }

    [Theory]
    [InlineData("Debug|Any CPU.ActiveCfg = Debug|Any CPU", "Debug|Any CPU.ActiveCfg = Release|Any CPU")]
    [InlineData("Debug|Any CPU", "Release|Any CPU")]
    public async Task a_solution_that_builds_another_configuration_is_partial(string mapped, string changed)
    {
        using var project = await CreateAsync();
        await ReplaceAsync(project.SolutionPath, mapped, changed);

        var loaded = await project.LoadAsync();

        ShouldBePartialBecauseOf(loaded, project.SolutionPath);
    }

    [Theory]
    [InlineData("Directory.Solution.targets", "<Target Name=\"Generate\" BeforeTargets=\"Build\"><Exec Command=\"generate\" /></Target>", true)]
    [InlineData("Directory.Solution.props", "<PropertyGroup><Configuration>Release</Configuration></PropertyGroup>", true)]
    [InlineData("Directory.Solution.props", "<Import Project=\"other.props\" />", true)]
    [InlineData("before.Packaged.sln.targets", "<Target Name=\"Generate\" BeforeTargets=\"Build\"><Exec Command=\"generate\" /></Target>", true)]
    [InlineData("after.Packaged.sln.targets", "<Target Name=\"Generate\" AfterTargets=\"Restore\"><Exec Command=\"generate\" /></Target>", true)]
    [InlineData("after.Other.sln.targets", "<Target Name=\"Generate\" BeforeTargets=\"Build\"><Exec Command=\"generate\" /></Target>", false)]
    [InlineData("Directory.Solution.targets", "<PropertyGroup><SampleNote>text</SampleNote></PropertyGroup><Target Name=\"Tell\" BeforeTargets=\"Build\"><Message Text=\"building\" /></Target>", false)]
    public async Task a_solution_build_file_is_partial_when_it_can_change_the_build(string name, string content, bool partial)
    {
        using var project = await CreateAsync();
        var path = Path.Combine(project.RootDir, name);
        await File.WriteAllTextAsync(path, $"<Project>{content}</Project>");

        var loaded = await project.LoadAsync();

        if (partial)
            ShouldBePartialBecauseOf(loaded, path);
        else
            ShouldHaveNoDifference(loaded);
    }

    [Theory]
    [InlineData("Marker.cs", true)]
    [InlineData("New.cs", true)]
    [InlineData("New.txt", false)]
    public async Task a_file_copied_where_a_project_compiles_it_is_partial(string name, bool partial)
    {
        using var project = await CreateAsync(
            $"<PropertyGroup><OutDir>$(MSBuildProjectDirectory)/</OutDir></PropertyGroup><ItemGroup><None Include=\"../shared/{name}\" Link=\"{name}\" CopyToOutputDirectory=\"PreserveNewest\" /></ItemGroup>");
        var shared = Directory.CreateDirectory(Path.Combine(project.RootDir, "shared")).FullName;
        await File.WriteAllTextAsync(Path.Combine(shared, name), "// replaced");

        var loaded = await project.LoadAsync();

        if (partial)
            ShouldBePartialBecauseOf(loaded, project.ProjectPath);
        else
            ShouldHaveNoDifference(loaded);
    }

    [Theory]
    [InlineData("bin/", false)]
    [InlineData("../out/", true)]
    [InlineData("../lib/", true)]
    [InlineData("../lib/generated/", true)]
    [InlineData("../lib/bin/", false)]
    public void a_nested_project_replaces_source_only_outside_every_output_folder(string outputFolder, bool replaces)
    {
        using var files = new WorkspaceLoaderTestProject();
        using var collection = new ProjectCollection();
        var use = new BuildOutputUse();
        Observe("", "<PropertyGroup><OutDir>bin/</OutDir></PropertyGroup><ItemGroup><Compile Include=\"Marker.cs\" /></ItemGroup>");
        Observe("lib", "<PropertyGroup><OutDir>bin/</OutDir></PropertyGroup><ItemGroup><Compile Include=\"Marker.cs\" /></ItemGroup>");
        var tests = Observe("tests", $"<PropertyGroup><OutDir>{outputFolder}</OutDir></PropertyGroup>"
                                     + "<ItemGroup><None Include=\"Sample.cs\" CopyToOutputDirectory=\"Always\" /></ItemGroup>");

        use.FilesThatReplaceSource().ShouldBe(replaces ? [tests] : []);

        string Observe(string folder, string content)
        {
            var path = Path.Combine(Directory.CreateDirectory(Path.Combine(files.RootDir, folder)).FullName, "Sample.proj");
            File.WriteAllText(path, $"<Project>{content}</Project>");
            var project = collection.LoadProject(path);
            use.Observe(project, [project.Xml]);
            return path;
        }
    }

    [Theory]
    [InlineData("<UseArtifactsOutput>true</UseArtifactsOutput>", true)]
    [InlineData("<UseArtifactsOutput Condition=\"'$(DesignTimeBuild)' != 'true'\">true</UseArtifactsOutput>", false)]
    public async Task artifacts_output_in_a_shared_build_file_is_complete(string property, bool complete)
    {
        using var project = await CreateAsync();
        await File.WriteAllTextAsync(Path.Combine(project.RootDir, "Directory.Build.props"),
            $"<Project><PropertyGroup>{property}</PropertyGroup></Project>");
        // The restore writes to the folder that the setting selects.
        var restored = Path.Combine(project.RootDir, "artifacts", "obj", "App");
        Directory.CreateDirectory(Path.GetDirectoryName(restored)!);
        Directory.Move(Path.Combine(project.ProjectDirectory, "obj"), restored);
        // The first load writes generated source to that folder, which no .gitignore leaves out here.
        await project.LoadAsync();

        var loaded = await project.LoadAsync();

        loaded.Completeness.State.ShouldBe(
            complete ? WorkspaceCompletenessState.Complete : WorkspaceCompletenessState.Partial,
            InputSet(loaded).Detail);
    }

    // The comparison is only right while the load uses the properties that the code expects it to use.
    [Fact]
    public async Task a_load_uses_the_properties_that_are_compared()
    {
        var expected = LoadProperties.SetByRoslyn;
        var reported = string.Concat(expected.Keys.Select(name =>
            $"<DefineConstants Condition=\"'$({name})' == '{expected[name]}'\">$(DefineConstants);SET_{name}</DefineConstants>"));
        using var project = await CreateAsync($"<PropertyGroup>{reported}</PropertyGroup>");

        var loaded = await project.LoadAsync();

        expected.ShouldNotBeEmpty();
        loaded.Solution.Projects.Single().ParseOptions!.PreprocessorSymbolNames
            .Where(name => name.StartsWith("SET_", StringComparison.Ordinal))
            .ShouldBe(expected.Keys.Select(name => $"SET_{name}"), ignoreOrder: true);
    }

    private static Task<RestoredPackageProject> CreateAsync(string projectXml = "") =>
        RestoredPackageProject.CreateAsync(projectXml: projectXml, hasBuildFiles: false);

    private static async Task ReplaceAsync(string path, string old, string replacement)
    {
        var text = await File.ReadAllTextAsync(path);
        text.ShouldContain(old);
        await File.WriteAllTextAsync(path, text.Replace(old, replacement, StringComparison.Ordinal));
    }

    private static SemanticInputOutcome InputSet(WorkspaceLoadResult loaded) =>
        loaded.Completeness.Acquisition.ShouldNotBeNull().Outcomes
            .Single(outcome => outcome.InputId == InputSetId);

    // Some of these projects cannot be reused, or refer to a project that does not exist.
    private static void ShouldHaveNoDifference(WorkspaceLoadResult loaded) =>
        (InputSet(loaded).Detail ?? "").ShouldNotContain(WorkspaceAcquisitionCollector.DifferentBuildDetail);

    private static void ShouldBePartialBecauseOf(WorkspaceLoadResult loaded, string path)
    {
        loaded.Completeness.State.ShouldBe(WorkspaceCompletenessState.Partial);
        InputSet(loaded).State.ShouldBe(SemanticInputState.Failed);
        InputSet(loaded).Detail.ShouldNotBeNull().ShouldContain($"{Path.GetFileName(path)} (");
    }
}
