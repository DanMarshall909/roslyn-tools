using RoslynTools.Core;

using Shouldly;

namespace RoslynTools.Tests.Infrastructure;

public sealed class WorkspaceEvaluationEvidenceTests
{
    private const string BeforeCompiler = "BeforeTargets=\"CoreCompile\"";

    private const string AnalyzerConfigurationStep =
        """
        <Target Name="AddGlobalAnalyzerConfigForPackage_Sample_Analyzers" BeforeTargets="CoreCompile" Condition="'$(SkipGlobalAnalyzerConfigForPackage)' != 'true'">
          <PropertyGroup>
            <_GlobalAnalyzerConfigAnalysisMode_Sample_Analyzers>$(AnalysisLevelSuffix)</_GlobalAnalyzerConfigAnalysisMode_Sample_Analyzers>
            <_GlobalAnalyzerConfigAnalysisMode_Sample_Analyzers Condition="'$(_GlobalAnalyzerConfigAnalysisMode_Sample_Analyzers)' == ''">$(AnalysisMode)</_GlobalAnalyzerConfigAnalysisMode_Sample_Analyzers>
            <_GlobalAnalyzerConfigAnalysisMode_Sample_Analyzers Condition="'$(_GlobalAnalyzerConfigAnalysisMode_Sample_Analyzers)' == 'AllEnabledByDefault'">All</_GlobalAnalyzerConfigAnalysisMode_Sample_Analyzers>
            <_GlobalAnalyzerConfigAnalysisMode_Sample_Analyzers Condition="'$(_GlobalAnalyzerConfigAnalysisMode_Sample_Analyzers)' == 'AllDisabledByDefault'">None</_GlobalAnalyzerConfigAnalysisMode_Sample_Analyzers>
            <_GlobalAnalyzerConfigAnalysisMode_Sample_Analyzers Condition="'$(_GlobalAnalyzerConfigAnalysisMode_Sample_Analyzers)' == ''">Default</_GlobalAnalyzerConfigAnalysisMode_Sample_Analyzers>
            <EffectiveCodeAnalysisTreatWarningsAsErrors Condition="'$(EffectiveCodeAnalysisTreatWarningsAsErrors)' == ''">$(CodeAnalysisTreatWarningsAsErrors)</EffectiveCodeAnalysisTreatWarningsAsErrors>
            <_GlobalAnalyzerConfigFileName_Sample_Analyzers_WarnAsErrorSuffix Condition="'$(EffectiveCodeAnalysisTreatWarningsAsErrors)' == 'true'">_warnaserror</_GlobalAnalyzerConfigFileName_Sample_Analyzers_WarnAsErrorSuffix>
            <_GlobalAnalyzerConfigFileName_Sample_Analyzers Condition="'$(Sample_AnalyzersRulesVersion)' != ''">AnalysisLevel_$(Sample_AnalyzersRulesVersion.Replace(".","_"))_$(_GlobalAnalyzerConfigAnalysisMode_Sample_Analyzers)$(_GlobalAnalyzerConfigFileName_Sample_Analyzers_WarnAsErrorSuffix).globalconfig</_GlobalAnalyzerConfigFileName_Sample_Analyzers>
            <_GlobalAnalyzerConfigFileName_Sample_Analyzers>$(_GlobalAnalyzerConfigFileName_Sample_Analyzers.ToLowerInvariant())</_GlobalAnalyzerConfigFileName_Sample_Analyzers>
            <_GlobalAnalyzerConfigDir_Sample_Analyzers Condition="'$(_GlobalAnalyzerConfigDir_Sample_Analyzers)' == ''">$(MSBuildThisFileDirectory)config</_GlobalAnalyzerConfigDir_Sample_Analyzers>
            <_GlobalAnalyzerConfigFile_Sample_Analyzers Condition="'$(_GlobalAnalyzerConfigFileName_Sample_Analyzers)' != ''">$(_GlobalAnalyzerConfigDir_Sample_Analyzers)\$(_GlobalAnalyzerConfigFileName_Sample_Analyzers)</_GlobalAnalyzerConfigFile_Sample_Analyzers>
          </PropertyGroup>
          <ItemGroup Condition="Exists('$(_GlobalAnalyzerConfigFile_Sample_Analyzers)')">
            <EditorConfigFiles Include="$(_GlobalAnalyzerConfigFile_Sample_Analyzers)" />
          </ItemGroup>
        </Target>
        """;

    private const string CoverageStep =
        """
        <Target Condition="'$(NETCoreSdkVersion)' != ''" Name="MsCoverageExtensionReferencedPathMaps" BeforeTargets="CoreCompile" DependsOnTargets="ResolveProjectReferences">
          <MSBuild Projects="@(AnnotatedProjects->'%(FullPath)')"
                   Targets="$(_msCoverageExtensionSourceRootTargetName)"
                   Properties="TargetFramework=%(AnnotatedProjects.NearestTargetFramework)"
                   SkipNonexistentTargets="true">
            <Output TaskParameter="TargetOutputs" ItemName="_msCoverageExtensionLocalTopLevelSourceRoot" />
          </MSBuild>
          <ItemGroup>
            <_msCoverageExtensionByProject Include="@(_msCoverageExtensionLocalTopLevelSourceRoot->'%(MSBuildSourceProjectFile)')" OriginalPath="%(Identity)" />
            <_msCoverageExtensionMapping Include="@(_msCoverageExtensionByProject->'%(Identity)|%(OriginalPath)=%(MappedPath)')" />
          </ItemGroup>
          <PropertyGroup>
            <_msCoverageExtensionSourceRootMappingFilePath>$([MSBuild]::EnsureTrailingSlash('$(OutputPath)')).msCoverageExtensionSourceRootsMapping_$(AssemblyName)</_msCoverageExtensionSourceRootMappingFilePath>
          </PropertyGroup>
          <WriteLinesToFile File="$(_msCoverageExtensionSourceRootMappingFilePath)" Lines="@(_msCoverageExtensionMapping)"
                            Overwrite="true" Encoding="Unicode" Condition="'@(_msCoverageExtensionMapping)'!=''" WriteOnlyWhenDifferent="true" />
          <ItemGroup>
            <FileWrites Include="$(_msCoverageExtensionSourceRootMappingFilePath)" Condition="'@(_msCoverageExtensionMapping)'!=''" />
          </ItemGroup>
        </Target>
        """;

    private const string EntryPointStep =
        """
        <Target Name="_GenerateTestingPlatformEntryPoint"
                Inputs="@(GenerateTestingPlatformEntryPointInputsCacheFilePath)" Outputs="$(_TestingPlatformEntryPointSourcePath)"
                Condition=" '$(GenerateTestingPlatformEntryPoint)' == 'true' ">
          <TestingPlatformEntryPointTask TestingPlatformEntryPointSourcePath="$(_TestingPlatformEntryPointSourcePath)"
                                         RootNamespace="$(RootNamespace)"
                                         Language="$(Language)">
            <Output TaskParameter="TestingPlatformEntryPointGeneratedFilePath" PropertyName="TestingPlatformEntryPointGeneratedFilePath" />
          </TestingPlatformEntryPointTask>
          <ItemGroup>
            <FileWrites Include="$(_TestingPlatformEntryPointSourcePath)" />
          </ItemGroup>
        </Target>
        """;

    public WorkspaceEvaluationEvidenceTests() => MsBuildFixture.Ensure();

    [Fact]
    public async Task unchanged_projects_give_the_same_value()
    {
        using var project = await RestoredPackageProject.CreateAsync();

        var first = await CollectAsync(project);
        var second = await CollectAsync(project);

        first.Doubt.ShouldBeNull();
        first.Value.ShouldNotBeNull();
        second.ShouldBe(first);
    }

    [Theory]
    [InlineData("new source in a project's folder")]
    [InlineData("package build file")]
    [InlineData("project file")]
    [InlineData("restore result")]
    [InlineData("new shared build file")]
    [InlineData("file that a condition looks for")]
    [InlineData("missing file that an item names")]
    [InlineData("assembly beside the project")]
    public async Task a_changed_input_gives_another_value(string change)
    {
        using var project = await RestoredPackageProject.CreateAsync(
            projectXml: "<PropertyGroup Condition=\"Exists('flag.txt')\"><Flag>1</Flag></PropertyGroup>"
                        + "<ItemGroup><None Include=\"named.txt\" /><Reference Include=\"Beside\" /></ItemGroup>");
        var before = await CollectAsync(project);
        before.Doubt.ShouldBeNull();

        var path = change switch
        {
            "new source in a project's folder" => Path.Combine(project.ProjectDirectory, "New.cs"),
            "package build file" => project.PropsPath,
            "project file" => project.ProjectPath,
            "restore result" => Path.Combine(project.ProjectDirectory, "obj", "project.assets.json"),
            "new shared build file" => Path.Combine(project.RootDir, "Directory.Build.props"),
            "file that a condition looks for" => Path.Combine(project.ProjectDirectory, "flag.txt"),
            "missing file that an item names" => Path.Combine(project.ProjectDirectory, "named.txt"),
            _ => Path.Combine(project.ProjectDirectory, "Beside.dll")
        };
        await File.WriteAllTextAsync(path, File.Exists(path)
            ? await File.ReadAllTextAsync(path) + Environment.NewLine
            : path.EndsWith(".props", StringComparison.Ordinal) ? "<Project />" : "");
        var after = await CollectAsync(project);

        after.Value.ShouldNotBeNull().ShouldNotBe(before.Value);
    }

    [Fact]
    public async Task a_change_in_a_referenced_project_gives_another_value()
    {
        using var other = new WorkspaceLoaderTestProject();
        var library = Path.Combine(other.CreateDirectory("Library"), "Library.csproj");
        await File.WriteAllTextAsync(library,
            "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>");
        using var project = await RestoredPackageProject.CreateAsync(
            projectXml: $"<ItemGroup><ProjectReference Include=\"{library}\" /></ItemGroup>");
        var before = await CollectAsync(project);

        await File.WriteAllTextAsync(Path.Combine(Path.GetDirectoryName(library)!, "New.cs"), "class New;");
        var after = await CollectAsync(project);

        before.Doubt.ShouldBeNull();
        after.Value.ShouldNotBeNull().ShouldNotBe(before.Value);
    }

    [Theory]
    [InlineData("<ItemGroup><Compile Include=\"Extra.cs\" /></ItemGroup>")]
    [InlineData("<Message Text=\"building $(AssemblyName)\" /><Warning Text=\"old\" Condition=\"'$(Old)' == 'true'\" />")]
    [InlineData("<PropertyGroup><Found Condition=\"Exists('$(MSBuildThisFileDirectory)x.txt')\">1</Found></PropertyGroup>")]
    [InlineData("<ItemGroup><Analyzer Remove=\"@(Analyzer->WithMetadataValue('NuGetPackageId', 'Sample'))\" /></ItemGroup>")]
    [InlineData("<PropertyGroup><Short>$([System.String]::Copy('$(AssemblyName)').ToLowerInvariant())</Short></PropertyGroup>")]
    [InlineData("<Error Text=\"Update to 8.0.402 (or later).\" Condition=\"'$(Old)' == 'true'\" />")]
    public async Task a_step_that_only_works_with_values_is_no_doubt(string body)
    {
        using var project = await RestoredPackageProject.CreateAsync(targets: Target(BeforeCompiler, body));

        (await CollectAsync(project)).Doubt.ShouldBeNull();
    }

    [Theory]
    [InlineData("<Exec Command=\"generate\" />")]
    [InlineData("<ReadLinesFromFile File=\"list.txt\" />")]
    [InlineData("<ItemGroup><Compile Include=\"generated\\*.cs\" /></ItemGroup>")]
    [InlineData("<PropertyGroup><Now>$([System.DateTime]::Now)</Now></PropertyGroup>")]
    [InlineData("<PropertyGroup><Text>$([System.IO.File]::ReadAllText('a.txt'))</Text></PropertyGroup>")]
    [InlineData("<PropertyGroup><Key>$(Registry:HKEY_CURRENT_USER\\Software@Name)</Key></PropertyGroup>")]
    [InlineData("<ItemGroup><Late Include=\"@(Compile)\" Condition=\"'%(ModifiedTime)' != ''\" /></ItemGroup>")]
    [InlineData("<ItemGroup><Late Include=\"@(Compile->Exists())\" /></ItemGroup>")]
    [InlineData("<PropertyGroup><P>a.txt</P><Q Condition=\"Exists('$(P)')\">1</Q></PropertyGroup>")]
    [InlineData("<CallTarget Targets=\"Other\" />")]
    [InlineData("<UnknownTask />")]
    [InlineData("<PropertyGroup><AssemblySearchPaths>vendor;$(AssemblySearchPaths)</AssemblySearchPaths></PropertyGroup>")]
    [InlineData("<PropertyGroup><ProjectAssetsFile>other.json</ProjectAssetsFile></PropertyGroup>")]
    [InlineData("<ItemGroup><Reference Include=\"Vendor.Api\" /></ItemGroup>")]
    [InlineData("<ItemGroup><Reference><HintPath>other.dll</HintPath></Reference></ItemGroup>")]
    [InlineData("<ItemGroup><ProjectReference Include=\"Other.csproj\" /></ItemGroup>")]
    [InlineData("<ItemGroup><Analyzer Include=\"..\\Generator.dll\" /></ItemGroup>")]
    [InlineData("<ItemGroup><TargetPathWithTargetPlatformMoniker Include=\"Extra.dll\" /></ItemGroup>")]
    [InlineData("<ItemGroup><AdditionalFiles Include=\"%(Source.Pattern)\" /></ItemGroup>")]
    [InlineData("<ItemGroup><AdditionalFiles Include=\"@(Source->'%(Pattern)')\" /></ItemGroup>")]
    [InlineData("<PropertyGroup><P>%(Source.Pattern)</P></PropertyGroup><ItemGroup><AdditionalFiles Include=\"$(P)\" /></ItemGroup>")]
    public async Task a_step_that_can_use_anything_else_is_a_doubt(string body)
    {
        using var project = await RestoredPackageProject.CreateAsync(targets: Target(BeforeCompiler, body));

        (await CollectAsync(project)).Doubt.ShouldNotBeNull().ShouldContain("Sample.Build.targets");
    }

    [Theory]
    [InlineData("BeforeTargets=\"Publish\"", false)]
    [InlineData("BeforeTargets=\"CoreCompile\" Condition=\"'$(NeverSet)' == 'true'\"", false)]
    [InlineData("BeforeTargets=\"CoreCompile\" Condition=\"'$(SetLater)' == 'true'\"", true)]
    [InlineData("BeforeTargets=\"CoreCompile\" Condition=\"'$(NeverSet)' == 'true' or '$(SetLater)' == 'true'\"", true)]
    [InlineData("AfterTargets=\"ResolveAssemblyReferences\"", true)]
    [InlineData("AfterTargets=\"$(Hook)\"", true)]
    [InlineData("BeforeTargets=\"CoreCompile\" Condition=\"'$(Joined)' == 'on'\"", true)]
    public async Task only_a_step_that_a_load_can_run_counts(string schedule, bool isDoubt)
    {
        var targets = "<Project><PropertyGroup><Hook>CoreCompile</Hook><Joined>@(Mode)</Joined></PropertyGroup>"
                      + "<Target Name=\"Setter\" BeforeTargets=\"CoreCompile\"><PropertyGroup><SetLater>true</SetLater></PropertyGroup></Target>"
                      + $"<Target Name=\"Step\" {schedule}><Exec Command=\"generate\" /></Target></Project>";
        using var project = await RestoredPackageProject.CreateAsync(targets: targets);

        ((await CollectAsync(project)).Doubt is not null).ShouldBe(isDoubt);
    }

    [Theory]
    [InlineData("<PropertyGroup><AssemblySearchPaths>C:\\libraries</AssemblySearchPaths></PropertyGroup>", "AssemblySearchPaths")]
    [InlineData("<PropertyGroup><SignAssembly>true</SignAssembly></PropertyGroup>", "SignAssembly")]
    [InlineData("<ItemGroup><COMReference Include=\"Library\" /></ItemGroup>", "Library")]
    [InlineData("<UsingTask TaskName=\"Csc\" AssemblyFile=\"mine.dll\" />", "Csc")]
    public async Task a_project_that_reads_more_than_it_names_is_a_doubt(string projectXml, string expected)
    {
        using var project = await RestoredPackageProject.CreateAsync(projectXml: projectXml);

        (await CollectAsync(project)).Doubt.ShouldNotBeNull().ShouldContain(expected);
    }

    [Theory]
    [InlineData("x.txt")]
    [InlineData("flags\\x.txt")]
    public async Task a_file_that_a_step_looks_for_gives_another_value(string name)
    {
        using var project = await RestoredPackageProject.CreateAsync(targets: Target(BeforeCompiler,
            $"<PropertyGroup><Found Condition=\"Exists('$(MSBuildThisFileDirectory){name}')\">1</Found></PropertyGroup>"));
        var before = await CollectAsync(project);

        var file = Path.Combine(Path.GetDirectoryName(project.TargetsPath)!, Path.Combine(name.Split('\\')));
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        await File.WriteAllTextAsync(file, "");
        var after = await CollectAsync(project);

        after.Value.ShouldNotBeNull().ShouldNotBe(before.Value);
    }

    [Fact]
    public async Task a_project_that_cannot_be_evaluated_is_a_doubt()
    {
        using var project = await RestoredPackageProject.CreateAsync(projectXml: "<Import Project=\"missing.props\" />");

        (await CollectAsync(project)).Doubt.ShouldNotBeNull().ShouldContain("could not be evaluated");
    }

    [Fact]
    public async Task a_new_commit_gives_another_value()
    {
        using var project = await RestoredPackageProject.CreateAsync();
        var git = Directory.CreateDirectory(Path.Combine(project.RootDir, ".git", "refs", "heads")).FullName;
        await File.WriteAllTextAsync(Path.Combine(project.RootDir, ".git", "HEAD"), "ref: refs/heads/main\n");
        await File.WriteAllTextAsync(Path.Combine(git, "main"), "first");
        var before = await CollectAsync(project);

        await File.WriteAllTextAsync(Path.Combine(git, "main"), "second");
        var after = await CollectAsync(project);

        after.Value.ShouldNotBeNull().ShouldNotBe(before.Value);
    }

    [Fact]
    public async Task a_restored_workspace_is_loaded_once_and_a_reused_one_is_judged_the_same()
    {
        using var project = await RestoredPackageProject.CreateAsync();
        using var trust = RepositoryTrustContext.UseExplicitTrust(project.RootDir);
        using var loader = new WorkspaceLoader();
        var doubts = new List<string?>();
        using IDisposable cacheLifetime = new ReadOnlyWorkspaceSessionCache(
            loader,
            WorkspaceInputFingerprint.CreateForAcquisition("registered"),
            new WorkspaceCacheTelemetry(cacheEvent => doubts.Add(cacheEvent.ReuseDoubt), _ => { }),
            evaluationEvidence: new WorkspaceEvaluationEvidence());
        var cache = (ReadOnlyWorkspaceSessionCache)cacheLifetime;

        using var first = await cache.AcquireAsync(project.SolutionPath);
        using var second = await cache.AcquireAsync(project.SolutionPath);
        await File.WriteAllTextAsync(Path.Combine(project.ProjectDirectory, "New.cs"), "class New;");
        using var changed = await cache.AcquireAsync(project.SolutionPath);

        doubts.ShouldAllBe(doubt => doubt == null);
        second.Solution.ShouldBeSameAs(first.Solution);
        second.Completeness.State.ShouldBe(WorkspaceCompletenessState.Complete);
        second.Completeness.Diagnostics.ShouldBe(first.Completeness.Diagnostics);
        changed.Solution.ShouldNotBeSameAs(first.Solution);
        changed.Solution.Projects.Single().Documents.ShouldContain(document => document.Name == "New.cs");
    }

    [Fact]
    public async Task a_shipped_step_that_chooses_an_analyzer_configuration_follows_its_folder()
    {
        using var project = await RestoredPackageProject.CreateAsync(targets: $"<Project>{AnalyzerConfigurationStep}</Project>");
        var folder = Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(project.TargetsPath)!, "config"));
        var before = await CollectAsync(project);

        await File.WriteAllTextAsync(Path.Combine(folder.FullName, "added.globalconfig"), "");
        var after = await CollectAsync(project);

        before.Doubt.ShouldBeNull();
        after.Value.ShouldNotBeNull().ShouldNotBe(before.Value);
    }

    [Theory]
    [InlineData("<AnalysisMode>..\\other</AnalysisMode>")]
    [InlineData("<_GlobalAnalyzerConfigDir_Sample_Analyzers>C:\\other</_GlobalAnalyzerConfigDir_Sample_Analyzers>")]
    public async Task a_shipped_analyzer_step_that_is_led_elsewhere_is_a_doubt(string property)
    {
        using var project = await RestoredPackageProject.CreateAsync(
            targets: $"<Project>{AnalyzerConfigurationStep}</Project>",
            projectXml: $"<PropertyGroup>{property}</PropertyGroup>");

        (await CollectAsync(project)).Doubt.ShouldNotBeNull();
    }

    [Theory]
    [InlineData("InitializeSourceRootMappedPaths", "", false)]
    [InlineData("GenerateCode", "", true)]
    [InlineData(
        "InitializeSourceRootMappedPaths",
        "<Target Name=\"Early\" BeforeTargets=\"CoreCompile\"><PropertyGroup><_msCoverageExtensionSourceRootTargetName>GenerateCode</_msCoverageExtensionSourceRootTargetName></PropertyGroup></Target>",
        true)]
    public async Task a_shipped_coverage_step_may_only_ask_for_source_roots(string called, string otherTarget, bool isDoubt)
    {
        using var project = await RestoredPackageProject.CreateAsync(
            targets: $"<Project><PropertyGroup><_msCoverageExtensionSourceRootTargetName>{called}</_msCoverageExtensionSourceRootTargetName></PropertyGroup>{otherTarget}{CoverageStep}</Project>");

        ((await CollectAsync(project)).Doubt is not null).ShouldBe(isDoubt);
    }

    [Theory]
    [InlineData("$(MSBuildThisFileDirectory)..\\tasks\\", "", false)]
    [InlineData("$(MSBuildThisFileDirectory)..\\..\\elsewhere\\", "", true)]
    [InlineData("$(MSBuildThisFileDirectory)..\\tasks\\", "<UsingTask TaskName=\"TestingPlatformEntryPointTask\" AssemblyFile=\"mine.dll\" />", true)]
    public async Task a_shipped_entry_point_step_must_run_the_task_of_its_own_package(string folder, string projectXml, bool isDoubt)
    {
        var targets = $"<Project><PropertyGroup><GenerateTestingPlatformEntryPoint>true</GenerateTestingPlatformEntryPoint><MicrosoftTestingPlatformMSBuildTaskFolder>{folder}</MicrosoftTestingPlatformMSBuildTaskFolder></PropertyGroup>"
                      + "<UsingTask TaskName=\"TestingPlatformEntryPointTask\" AssemblyFile=\"$(MicrosoftTestingPlatformMSBuildTaskFolder)Microsoft.Testing.Platform.MSBuild.dll\" />"
                      + "<Target Name=\"Start\" BeforeTargets=\"CoreCompile\" DependsOnTargets=\"_GenerateTestingPlatformEntryPoint\" />"
                      + $"{EntryPointStep}</Project>";
        using var project = await RestoredPackageProject.CreateAsync(targets: targets, projectXml: projectXml);

        ((await CollectAsync(project)).Doubt is not null).ShouldBe(isDoubt);
    }

    [Fact]
    public async Task a_file_that_only_a_real_build_imports_counts()
    {
        const string imported = "<Import Project=\"real.props\" Condition=\"'$(DesignTimeBuild)' != 'true' and Exists('real.props')\" />";
        using var project = await RestoredPackageProject.CreateAsync(projectXml: imported);
        var before = await CollectAsync(project);

        await File.WriteAllTextAsync(Path.Combine(project.ProjectDirectory, "real.props"), "<Project />");
        var after = await CollectAsync(project);

        after.Value.ShouldNotBeNull().ShouldNotBe(before.Value);
    }

    [Theory]
    [InlineData("Directory.Build.rsp")]
    [InlineData("Directory.Solution.props")]
    public async Task a_new_file_that_changes_the_real_build_counts(string name)
    {
        using var project = await RestoredPackageProject.CreateAsync();
        var before = await CollectAsync(project);

        await File.WriteAllTextAsync(Path.Combine(project.RootDir, name), "");
        var after = await CollectAsync(project);

        after.Value.ShouldNotBeNull().ShouldNotBe(before.Value);
    }

    [Fact]
    public async Task a_replaced_target_that_a_load_asks_for_is_a_doubt()
    {
        const string replaced = "<Target Name=\"GetTargetPath\" Returns=\"@(Own)\"><ItemGroup><Own Include=\"Extra.dll\" /></ItemGroup></Target>";
        using var project = await RestoredPackageProject.CreateAsync(targets: $"<Project>{replaced}</Project>");

        (await CollectAsync(project)).Doubt.ShouldNotBeNull().ShouldContain("GetTargetPath");
    }

    [Fact]
    public async Task a_step_that_depends_on_an_item_list_is_a_doubt()
    {
        const string targets = "<Project><Target Name=\"Step\" BeforeTargets=\"CoreCompile\" DependsOnTargets=\"@(Steps)\" /></Project>";
        using var project = await RestoredPackageProject.CreateAsync(targets: targets);

        (await CollectAsync(project)).Doubt.ShouldNotBeNull().ShouldContain("Step");
    }

    [Fact]
    public async Task a_file_that_cannot_be_read_is_a_doubt_and_no_failure()
    {
        using var project = await RestoredPackageProject.CreateAsync();
        var path = Path.Combine(project.ProjectDirectory, "locked.txt");
        await using var locked = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);

        (await CollectAsync(project)).Doubt.ShouldNotBeNull().ShouldContain("locked.txt");
    }

    [Theory]
    [InlineData("Microsoft.Common.targets/ImportAfter/Corp.targets", false)]
    [InlineData("Microsoft.Common.targets/ImportAfter/Microsoft.TestPlatform.ImportAfter.targets", true)]
    [InlineData("v17.0/Custom.After.Microsoft.Common.targets", false)]
    [InlineData("v17.0/Custom.Before.Microsoft.CSharp.targets", false)]
    [InlineData("Microsoft.Common.CurrentVersion.targets", true)]
    public void a_hook_file_that_was_added_to_the_sdk_is_not_the_sdks_own(string file, bool isShipped) =>
        PackageBuildFiles.IsShippedWithSdk(Path.Combine(Path.GetTempPath(), file)).ShouldBe(isShipped);

    [Fact]
    public void what_an_added_hook_file_imports_is_not_the_sdks_own_either()
    {
        const string hook = "sdk/ImportAfter/Corp.targets";
        const string shipped = "sdk/ImportAfter/Microsoft.TestPlatform.ImportAfter.targets";
        (string, string)[] imports =
        [
            ("sdk/Common.targets", hook), (hook, "sdk/Corp/First.targets"),
            ("sdk/Corp/First.targets", "sdk/Corp/Second.targets"),
            ("sdk/Common.targets", shipped), (shipped, "sdk/TestPlatform.targets")
        ];

        PackageBuildFiles.FindAddedToSdk(imports)
            .ShouldBe([hook, "sdk/Corp/First.targets", "sdk/Corp/Second.targets"], ignoreOrder: true);
    }

    private static Task<WorkspaceEvaluation> CollectAsync(RestoredPackageProject project) =>
        ((IWorkspaceEvaluationEvidence)new WorkspaceEvaluationEvidence())
        .CollectAsync(project.SolutionPath, CancellationToken.None);

    private static string Target(string schedule, string body) =>
        $"<Project><Target Name=\"Step\" {schedule}>{body}</Target></Project>";
}
