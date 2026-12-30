using System.Runtime.CompilerServices;

using Microsoft.Build.Construction;
using Microsoft.Build.Evaluation;

using RoslynTools.Core;
using Shouldly;

namespace RoslynTools.Tests.Infrastructure;

/// <summary>
///     Loads real projects whose restored package adds MSBuild files. Such a project may be complete
///     only when nothing in those files can change what a real build compiles.
/// </summary>
public class PackageBuildFilesCompleteness
{
    private const string InputSetId = "workspace:input-set";
    private const string Defines = "<DefineConstants>$(DefineConstants);REAL_BUILD</DefineConstants>";

    // The shape Microsoft.NET.Test.Sdk ships.
    private const string TestEntryPointTargets =
        """
        <Project InitialTargets="GenerateProgramFile">
          <PropertyGroup>
            <OutputType>Exe</OutputType>
            <GeneratedProgramFile Condition="'$(GeneratedProgramFile)' == ''">$(MSBuildThisFileDirectory)Microsoft.NET.Test.Sdk.Program$(DefaultLanguageSourceExtension)</GeneratedProgramFile>
            <GenerateProgramFile Condition="'$(GenerateProgramFile)' == ''">true</GenerateProgramFile>
          </PropertyGroup>
          <Target Name="GenerateProgramFile" Condition="'$(GenerateProgramFile)' == 'true'">
            <ItemGroup Condition="'$(Language)' == 'VB' or '$(Language)' == 'C#'">
              <RemoveExistingMicrosoftNETTestSdkProgram Include="@(Compile)" Condition="'%(FileName)' == 'Microsoft.NET.Test.Sdk.Program'" />
              <Compile Remove="@(RemoveExistingMicrosoftNETTestSdkProgram)" />
              <Compile Include="$(GeneratedProgramFile)"/>
            </ItemGroup>
            <ItemGroup Condition="'$(Language)' == 'F#'">
              <ProgramCompiles Include="@(Compile)" Condition="'%(Identity)' == 'Program.fs'" />
              <CompileAfter Include="$(GeneratedProgramFile)" Condition="@(ProgramCompiles-&gt;Count()) == 0" />
            </ItemGroup>
            <Warning Condition="@(ProgramCompiles-&gt;Count()) != 0" Text="A 'Program.fs' file can be automatically generated for F# .NET Core test projects. To fix this warning, either delete the file from the project, or set the &lt;GenerateProgramFile&gt; property to 'false'." />
          </Target>
        </Project>
        """;

    private const string EntryPointCondition = "Condition=\"'$(GenerateProgramFile)' == 'true'\"";

    // The shape System.Text.Json and the Microsoft.Extensions packages ship.
    private const string AnalyzerTargets =
        """
        <Project>
          <Target Name="_Sample_BuildGatherAnalyzers">
            <ItemGroup><_Sample_BuildAnalyzer Include="@(Analyzer)" Condition="'%(Analyzer.NuGetPackageId)' == 'Sample.Build'" /></ItemGroup>
          </Target>
          <Target Name="_Sample_BuildAnalyzerMultiTargeting" Condition="'$(SupportsRoslynComponentVersioning)' != 'true'" AfterTargets="ResolvePackageDependenciesForBuild;ResolveNuGetPackageAssets" DependsOnTargets="_Sample_BuildGatherAnalyzers">
            <ItemGroup><Analyzer Remove="@(_Sample_BuildAnalyzer)" Condition="$([System.String]::Copy('%(_Sample_BuildAnalyzer.Identity)').IndexOf('roslyn4')) &gt;= 0" /></ItemGroup>
          </Target>
          <Target Name="_Sample_BuildRemoveAnalyzers" Condition="'$(DisableSampleBuildSourceGenerator)' == 'true'" AfterTargets="ResolvePackageDependenciesForBuild;ResolveNuGetPackageAssets" DependsOnTargets="_Sample_BuildGatherAnalyzers">
            <ItemGroup><Analyzer Remove="@(_Sample_BuildAnalyzer)" /></ItemGroup>
          </Target>
        </Project>
        """;

    // The shape Microsoft.Extensions.Configuration.Binder ships.
    private const string BinderTargets =
        """
        <Project InitialTargets="NETStandardCompatError_Sample_Build">
          <PropertyGroup Condition="'$(EnableConfigurationBindingGenerator)' == 'true'">
            <InterceptorsPreviewNamespaces>$(InterceptorsPreviewNamespaces);Sample.Build.SourceGeneration</InterceptorsPreviewNamespaces>
          </PropertyGroup>
          <Target Name="_Sample_Build_RemoveAnalyzer" Condition="'$(EnableConfigurationBindingGenerator)' != 'true'" AfterTargets="ResolvePackageDependenciesForBuild;ResolveNuGetPackageAssets">
            <ItemGroup><Analyzer Remove="@(Analyzer->WithMetadataValue('NuGetPackageId', 'Sample.Build'))" /></ItemGroup>
          </Target>
          <Target Name="NETStandardCompatError_Sample_Build" Condition="'$(SuppressTfmSupportBuildWarnings)' == ''">
            <PropertyGroup>
              <_Sample_Build_Compatible_TargetFramework Condition="$([MSBuild]::IsTargetFrameworkCompatible('$(TargetFramework)', 'netcoreapp2.0')) AND !$([MSBuild]::IsTargetFrameworkCompatible('$(TargetFramework)', 'net8.0'))">net8.0</_Sample_Build_Compatible_TargetFramework>
            </PropertyGroup>
            <Warning Condition="'$(_Sample_Build_Compatible_TargetFramework)' != ''" Text="Sample.Build doesn't support $(TargetFramework)." />
          </Target>
        </Project>
        """;

    // What coverlet.collector 10.1.1 ships. Version 6.0.0 differs in the copied files and the SDK version.
    private const string CoverletTargets =
        """
        <Project>
          <Target Name="CopyCoverletDataCollectorFiles" AfterTargets="ComputeFilesToPublish">
            <ItemGroup>
              <CoverletDataCollectorFiles Include="$(MSBuildThisFileDirectory)\**\*.*" />
              <CoverletDataCollectorFiles Remove="@(ResolvedFileToPublish->'$(MSBuildThisFileDirectory)%(Filename)%(Extension)')" />
            </ItemGroup>
            <Copy SourceFiles="@(CoverletDataCollectorFiles)" DestinationFolder="$(PublishDir)%(RecursiveDir)" />
          </Target>
          <Target Name="SetXPlatDataCollectorPath" BeforeTargets="VSTest">
            <PropertyGroup>
              <VSTestTestAdapterPath>$(VSTestTestAdapterPath);$(MSBuildThisFileDirectory)</VSTestTestAdapterPath>
            </PropertyGroup>
          </Target>
          <PropertyGroup>
            <_CoverletSdkNETCoreSdkVersion>$(NETCoreSdkVersion)</_CoverletSdkNETCoreSdkVersion>
            <_CoverletSdkNETCoreSdkVersion Condition="$(_CoverletSdkNETCoreSdkVersion.Contains('-'))">$(_CoverletSdkNETCoreSdkVersion.Split('-')[0])</_CoverletSdkNETCoreSdkVersion>
            <_CoverletSdkMinVersionWithDependencyTarget>8.0.100</_CoverletSdkMinVersionWithDependencyTarget>
            <_CoverletSourceRootTargetName>CoverletGetPathMap</_CoverletSourceRootTargetName>
            <_CoverletSourceRootTargetName Condition="'$([System.Version]::Parse($(_CoverletSdkNETCoreSdkVersion)).CompareTo($([System.Version]::Parse($(_CoverletSdkMinVersionWithDependencyTarget)))))' &gt;= '0' ">InitializeSourceRootMappedPaths</_CoverletSourceRootTargetName>
          </PropertyGroup>
          <Target Name="ReferencedPathMaps" BeforeTargets="CoreCompile" DependsOnTargets="ResolveProjectReferences">
            <MSBuild Projects="@(AnnotatedProjects->'%(FullPath)')" Targets="$(_CoverletSourceRootTargetName)" Properties="TargetFramework=%(AnnotatedProjects.NearestTargetFramework)" SkipNonexistentTargets="true">
              <Output TaskParameter="TargetOutputs" ItemName="_LocalTopLevelSourceRoot" />
            </MSBuild>
            <ItemGroup>
              <_byProject Include="@(_LocalTopLevelSourceRoot->'%(MSBuildSourceProjectFile)')" OriginalPath="%(Identity)" />
              <_mapping Include="@(_byProject->'%(Identity)|%(OriginalPath)=%(MappedPath)')" />
            </ItemGroup>
            <PropertyGroup>
              <_sourceRootMappingFilePath>$([MSBuild]::EnsureTrailingSlash('$(OutputPath)'))CoverletSourceRootsMapping_$(AssemblyName)</_sourceRootMappingFilePath>
            </PropertyGroup>
            <WriteLinesToFile File="$(_sourceRootMappingFilePath)" Lines="@(_mapping)" Overwrite="true" Encoding="Unicode" Condition="'@(_mapping)'!=''" WriteOnlyWhenDifferent="true" />
            <ItemGroup>
              <FileWrites Include="$(_sourceRootMappingFilePath)" Condition="'@(_mapping)'!=''" />
            </ItemGroup>
          </Target>
        </Project>
        """;

    // What Microsoft.CodeCoverage 18.11.0 and 18.12.0 ship.
    private const string CodeCoverageTargets =
        """
        <Project>
          <Target Name="CopyTraceDataCollectorArtifacts" AfterTargets="ComputeFilesToPublish">
            <ItemGroup>
              <TraceDataCollectorArtifacts Include="$(MSBuildThisFileDirectory)\**\*.*" />
              <!-- Keep the layout. -->
              <ResolvedFileToPublish Include="@(TraceDataCollectorArtifacts)">
                <RelativePath>Microsoft.CodeCoverage/%(RecursiveDir)%(Filename)%(Extension)</RelativePath>
                <CopyToPublishDirectory>Always</CopyToPublishDirectory>
                <ExcludeFromSingleFile>true</ExcludeFromSingleFile>
              </ResolvedFileToPublish>
            </ItemGroup>
          </Target>
          <Target Name="ExcludeTraceDataCollectorArtifactsFromWasmBundle" AfterTargets="_GetDefaultWasmAssembliesToBundle">
            <ItemGroup>
              <WasmAssembliesToBundle Remove="$([MSBuild]::EnsureTrailingSlash('$(PublishDir)'))Microsoft.CodeCoverage/**/*.dll" />
            </ItemGroup>
          </Target>
          <PropertyGroup Condition="'$(NETCoreSdkVersion)' != '' and '$(DisableMsCoverageReferencedPathMaps)' != 'true'">
            <_msCoverageSdkNETCoreSdkVersion>$(NETCoreSdkVersion)</_msCoverageSdkNETCoreSdkVersion>
            <_msCoverageSdkNETCoreSdkVersion Condition="$(_msCoverageSdkNETCoreSdkVersion.Contains('-'))">$(_msCoverageSdkNETCoreSdkVersion.Split('-')[0])</_msCoverageSdkNETCoreSdkVersion>
            <_msCoverageSdkMinVersionWithDependencyTarget>6.0.100</_msCoverageSdkMinVersionWithDependencyTarget>
            <_msCoverageSourceRootTargetName>MsCoverageGetPathMap</_msCoverageSourceRootTargetName>
            <_msCoverageSourceRootTargetName Condition="'$([System.Version]::Parse($(_msCoverageSdkNETCoreSdkVersion)).CompareTo($([System.Version]::Parse($(_msCoverageSdkMinVersionWithDependencyTarget)))))' &gt;= '0' ">InitializeSourceRootMappedPaths</_msCoverageSourceRootTargetName>
          </PropertyGroup>
          <Target Condition="'$(NETCoreSdkVersion)' != '' and '$(DisableMsCoverageReferencedPathMaps)' != 'true' and '$(DesignTimeBuild)' != 'true'" Name="MsCoverageReferencedPathMaps" BeforeTargets="CoreCompile" DependsOnTargets="ResolveProjectReferences">
            <MSBuild Projects="@(AnnotatedProjects->'%(FullPath)')" Targets="$(_msCoverageSourceRootTargetName)" Properties="TargetFramework=%(AnnotatedProjects.NearestTargetFramework)" BuildInParallel="true" SkipNonexistentTargets="true">
              <Output TaskParameter="TargetOutputs" ItemName="_msCoverageLocalTopLevelSourceRoot" />
            </MSBuild>
            <ItemGroup>
              <_msCoverageByProject Include="@(_msCoverageLocalTopLevelSourceRoot->'%(MSBuildSourceProjectFile)')" OriginalPath="%(Identity)" />
              <_msCoverageMapping Include="@(_msCoverageByProject->'%(Identity)|%(OriginalPath)=%(MappedPath)')" />
            </ItemGroup>
            <PropertyGroup>
              <_msCoverageSourceRootMappingFilePath>$([MSBuild]::EnsureTrailingSlash('$(OutputPath)')).msCoverageSourceRootsMapping_$(AssemblyName)</_msCoverageSourceRootMappingFilePath>
            </PropertyGroup>
            <WriteLinesToFile File="$(_msCoverageSourceRootMappingFilePath)" Lines="@(_msCoverageMapping)" Overwrite="true" Encoding="Unicode" Condition="'@(_msCoverageMapping)'!=''" WriteOnlyWhenDifferent="true" />
            <ItemGroup>
              <FileWrites Include="$(_msCoverageSourceRootMappingFilePath)" Condition="'@(_msCoverageMapping)'!=''" />
            </ItemGroup>
          </Target>
        </Project>
        """;

    // What Microsoft.CodeCoverage ships up to 18.4.0. Version 17.8.0 has only this target.
    private const string OlderCodeCoverageTargets =
        """
        <Project>
          <Target Name="CopyTraceDataCollectorArtifacts" AfterTargets="ComputeFilesToPublish">
            <ItemGroup>
              <TraceDataCollectorArtifacts Include="$(MSBuildThisFileDirectory)\**\*.*" />
            </ItemGroup>
            <Copy SourceFiles="@(TraceDataCollectorArtifacts)" DestinationFolder="$(PublishDir)%(RecursiveDir)" />
          </Target>
        </Project>
        """;

    private const string DesignTimeCondition = " and '$(DesignTimeBuild)' != 'true'";

    static PackageBuildFilesCompleteness()
    {
        MsBuildFixture.Ensure();
    }

    [Fact]
    public async Task unchanged_package_build_files_that_only_set_properties_are_complete()
    {
        using var project = await RestoredPackageProject.CreateAsync();

        var loaded = await project.LoadAsync();

        ShouldBeComplete(loaded);
    }

    [Theory]
    [InlineData(EntryPointCondition)]
    [InlineData("Condition=\"'$(GenerateProgramFile)' == 'true' AND '$(UseWinUI)' != 'true' AND '$(UseUwpTools)' != 'true'\"")]
    public async Task the_test_sdk_entry_point_is_complete(string condition)
    {
        using var project = await CreateWithEntryPointAsync(
            TestEntryPointTargets.Replace(EntryPointCondition, condition, StringComparison.Ordinal));

        var loaded = await project.LoadAsync();

        ShouldBeComplete(loaded);
    }

    [Theory]
    [InlineData("SampleLoad", "Condition=\"'$(GenerateProgramFile)' == 'true' AND '$(SampleLoad)' != 'true'\"")]
    [InlineData("GenerateProgramFile", EntryPointCondition)]
    [InlineData("SampleLoad", EntryPointCondition + " DependsOnTargets=\"Mode\"")]
    public async Task an_entry_point_that_depends_on_another_target_is_partial(string property, string attributes)
    {
        using var project = await CreateWithEntryPointAsync(TestEntryPointTargets
            .Replace(EntryPointCondition, attributes, StringComparison.Ordinal)
            .Replace("InitialTargets=\"", "InitialTargets=\"Mode;", StringComparison.Ordinal)
            .Replace(
                "</Project>",
                $"<Target Name=\"Mode\"><PropertyGroup><{property}>$(DesignTimeBuild)</{property}></PropertyGroup></Target></Project>",
                StringComparison.Ordinal));

        var loaded = await project.LoadAsync();

        ShouldBePartialBecauseOf(loaded, project.TargetsPath);
    }

    [Fact]
    public async Task an_entry_point_whose_items_another_target_fills_is_partial()
    {
        using var project = await CreateWithEntryPointAsync(TestEntryPointTargets
            .Replace("InitialTargets=\"", "InitialTargets=\"Mode;", StringComparison.Ordinal)
            .Replace(
                "</Project>",
                "<Target Name=\"Mode\"><ItemGroup><RemoveExistingMicrosoftNETTestSdkProgram Include=\"@(Compile)\" Condition=\"'$(DesignTimeBuild)' == 'true'\" /></ItemGroup></Target></Project>",
                StringComparison.Ordinal));

        var loaded = await project.LoadAsync();

        ShouldBePartialBecauseOf(loaded, project.TargetsPath);
    }

    [Theory]
    [InlineData(AnalyzerTargets)]
    [InlineData(BinderTargets)]
    public async Task analyzers_removed_by_a_project_switch_are_complete(string targets)
    {
        using var project = await RestoredPackageProject.CreateAsync(targets: targets);

        var loaded = await project.LoadAsync();

        ShouldBeComplete(loaded);
    }

    [Theory]
    [InlineData("'$(DisableSampleBuildSourceGenerator)' == 'true'", "Exists('$(OutputPath)marker')")]
    [InlineData("'$(DisableSampleBuildSourceGenerator)' == 'true'", "'$(ResolveAssemblyReferencesSilent)' == 'true'")]
    [InlineData("Name=\"_Sample_BuildGatherAnalyzers\"", "Name=\"_Sample_BuildGatherAnalyzers\" BeforeTargets=\"BeforeBuild\"")]
    [InlineData("'%(Analyzer.NuGetPackageId)' == 'Sample.Build'", "'@(ReferencePath)' == ''")]
    [InlineData("</Project>", "<Target Name=\"SampleMark\" AfterTargets=\"ResolvePackageDependenciesForBuild;ResolveNuGetPackageAssets\"><ItemGroup><SampleMarker Include=\"obj/**/*.dll\" /><Analyzer Remove=\"@(Analyzer)\" Condition=\"'@(SampleMarker)' == ''\" /></ItemGroup></Target></Project>")]
    [InlineData("</Project>", "<PropertyGroup><BuildDependsOn>_Sample_BuildRemoveAnalyzers;$(BuildDependsOn)</BuildDependsOn></PropertyGroup></Project>")]
    [InlineData("</Project>", "<Target Name=\"SampleMode\" BeforeTargets=\"ResolvePackageAssets\"><PropertyGroup><DisableSampleBuildSourceGenerator>$(DesignTimeBuild)</DisableSampleBuildSourceGenerator></PropertyGroup></Target></Project>")]
    [InlineData("</Project>", "<Target Name=\"SampleMap\" BeforeTargets=\"CoreCompile\"><MSBuild Projects=\"@(AnnotatedProjects->'%(FullPath)')\" Targets=\"InitializeSourceRootMappedPaths\" Properties=\"TargetFramework=%(AnnotatedProjects.NearestTargetFramework)\"><Output TaskParameter=\"TargetOutputs\" ItemName=\"_Sample_BuildAnalyzer\" /></MSBuild></Target></Project>")]
    public async Task an_analyzer_removal_that_depends_on_build_state_is_partial(string shipped, string changed)
    {
        AnalyzerTargets.ShouldContain(shipped);
        using var project = await RestoredPackageProject.CreateAsync(
            targets: AnalyzerTargets.Replace(shipped, changed, StringComparison.Ordinal));

        var loaded = await project.LoadAsync();

        ShouldBePartialBecauseOf(loaded, project.TargetsPath);
    }

    [Theory]
    [InlineData(AnalyzerTargets, "SupportsRoslynComponentVersioning")]
    [InlineData(BinderTargets, "EnableConfigurationBindingGenerator")]
    public async Task an_analyzer_switch_that_a_target_sets_is_partial(string targets, string property)
    {
        using var project = await RestoredPackageProject.CreateAsync(targets: targets.Replace(
            "</Project>",
            $"<Target Name=\"SampleMode\" BeforeTargets=\"ResolvePackageAssets\"><PropertyGroup><{property}>$(DesignTimeBuild)</{property}></PropertyGroup></Target></Project>",
            StringComparison.Ordinal));

        var loaded = await project.LoadAsync();

        ShouldBePartialBecauseOf(loaded, project.TargetsPath);
    }

    [Theory]
    [InlineData(CoverletTargets, "8.0.100", "8.0.100")]
    [InlineData(CoverletTargets, @"\**\*.*", @"\*.*")]
    [InlineData(CoverletTargets, "8.0.100", "3.1.300")]
    [InlineData(CodeCoverageTargets, "6.0.100", "6.0.100")]
    [InlineData(CodeCoverageTargets, DesignTimeCondition, "", " BuildInParallel=\"true\"")]
    [InlineData(OlderCodeCoverageTargets, "", "")]
    public async Task coverage_collector_targets_are_complete(
        string targets, string shipped, string otherVersion, string removed = "")
    {
        targets.ShouldContain(shipped);
        targets.ShouldContain(removed);
        if (shipped.Length > 0)
            targets = targets.Replace(shipped, otherVersion, StringComparison.Ordinal);
        if (removed.Length > 0)
            targets = targets.Replace(removed, "", StringComparison.Ordinal);
        using var project = await RestoredPackageProject.CreateAsync(targets: targets);

        var loaded = await project.LoadAsync();

        ShouldBeComplete(loaded);
    }

    [Theory]
    [InlineData("Lines=\"@(_mapping)\"", "Lines=\"class Extra {}\"")]
    [InlineData("BeforeTargets=\"CoreCompile\"", "BeforeTargets=\"BeforeBuild\"")]
    [InlineData("DependsOnTargets=\"ResolveProjectReferences\"", "DependsOnTargets=\"ResolveProjectReferences\" Condition=\"'$(DesignTimeBuild)' != 'true'\"")]
    [InlineData("%(Identity)|%(OriginalPath)=%(MappedPath)", "class Extra {}")]
    [InlineData("CoverletSourceRootsMapping_$(AssemblyName)", "SampleMapping_$(AssemblyName)")]
    [InlineData("SourceFiles=\"@(CoverletDataCollectorFiles)\"", "SourceFiles=\"$(MSBuildThisFileDirectory)Extra.cs\"")]
    [InlineData("$(PublishDir)%(RecursiveDir)", "$(PublishDir)../%(RecursiveDir)")]
    [InlineData(">CoverletGetPathMap<", ">InitializeSourceRootMappedPaths<")]
    [InlineData("</Project>", "<ItemGroup><AnnotatedProjects Include=\"$(MSBuildThisFileDirectory)generate.proj\" /></ItemGroup></Project>")]
    [InlineData("</Project>", "<PropertyGroup><BuildDependsOn>CopyCoverletDataCollectorFiles;$(BuildDependsOn)</BuildDependsOn></PropertyGroup></Project>")]
    [InlineData("</Project>", "<PropertyGroup><PublishDir>$(MSBuildProjectDirectory)/</PublishDir></PropertyGroup></Project>")]
    [InlineData("</Project>", "<PropertyGroup><PublishDirName>../../..</PublishDirName></PropertyGroup></Project>")]
    [InlineData("</Project>", "<PropertyGroup><BuildDependsOn>ComputeAndCopyFilesToPublishDirectory;$(BuildDependsOn)</BuildDependsOn></PropertyGroup></Project>")]
    [InlineData("</Project>", "<PropertyGroup><BuildDependsOn>ComputeFilesToPublish;$(BuildDependsOn)</BuildDependsOn></PropertyGroup></Project>")]
    [InlineData("</Project>", "<Target Name=\"SampleFill\" BeforeTargets=\"CoreCompile\"><ItemGroup><_mapping Include=\"class Extra {}\" /></ItemGroup></Target></Project>")]
    public async Task a_coverage_target_that_is_not_as_shipped_is_partial(string shipped, string changed)
    {
        CoverletTargets.ShouldContain(shipped);
        using var project = await RestoredPackageProject.CreateAsync(
            targets: CoverletTargets.Replace(shipped, changed, StringComparison.Ordinal));

        var loaded = await project.LoadAsync();

        ShouldBePartialBecauseOf(loaded, project.TargetsPath);
    }

    [Theory]
    [InlineData(CoverletTargets, "Copy%43overletDataCollectorFiles")]
    [InlineData(CoverletTargets, "CopyCoverlet$(SampleNothing)DataCollectorFiles")]
    [InlineData(CoverletTargets, "Compute%46ilesToPublish")]
    [InlineData(AnalyzerTargets, "%5FSample_BuildRemoveAnalyzers")]
    public async Task a_shipped_target_that_a_property_starts_under_a_disguised_name_is_partial(
        string targets, string name)
    {
        using var project = await RestoredPackageProject.CreateAsync(targets: targets.Replace(
            "</Project>",
            $"<PropertyGroup><CoreCompileDependsOn>{name};$(CoreCompileDependsOn)</CoreCompileDependsOn></PropertyGroup></Project>",
            StringComparison.Ordinal));

        var loaded = await project.LoadAsync();

        ShouldBePartialBecauseOf(loaded, project.TargetsPath);
    }

    [Theory]
    [InlineData("<Project><Target Name=\"Sample\" AfterTargets=\"ComputeFilesToPublish\"><Copy SourceFiles=\"Extra.txt\" DestinationFolder=\"$(PublishDir)\" /></Target></Project>")]
    [InlineData("<Project><Target Name=\"Sample\" BeforeTargets=\"BeforeBuild\"><ItemGroup><FileWrites Include=\"Extra.cs\" /></ItemGroup></Target></Project>")]
    [InlineData("<Project><Target Name=\"Sample\" BeforeTargets=\"BeforeBuild\"><ItemGroup><ResolvedFileToPublish Include=\"Extra.cs\" /></ItemGroup></Target></Project>")]
    [InlineData("<Project><Target Name=\"Sample\" BeforeTargets=\"BeforeBuild\"><PropertyGroup><VSTestTestAdapterPath>Extra</VSTestTestAdapterPath></PropertyGroup></Target></Project>")]
    [InlineData("<Project><Target Name=\"Sample\" BeforeTargets=\"BeforeBuild\" DependsOnTargets=\"ResolveProjectReferences\"><Message Text=\"early\" /></Target></Project>")]
    [InlineData("<Project DefaultTargets=\"Sample\"><Target Name=\"Sample\"><Message Text=\"instead\" /></Target></Project>")]
    public async Task an_unknown_target_that_does_more_than_private_work_is_partial(string targets)
    {
        using var project = await RestoredPackageProject.CreateAsync(targets: targets);

        var loaded = await project.LoadAsync();

        ShouldBePartialBecauseOf(loaded, project.TargetsPath);
    }

    // The SDK passes these to source generators. It reads the names from items and properties.
    [Theory]
    [InlineData("<ItemGroup><CompilerVisibleProperty Include=\"SampleMode\" /></ItemGroup>")]
    [InlineData("<ItemGroup><CompilerVisibleProperty Include=\"Sample%4Dode\" /></ItemGroup>")]
    [InlineData("<ItemGroup><CompilerVisibleItemMetadata Include=\"AdditionalFiles\" MetadataName=\"Sample%4Dode\" /></ItemGroup>")]
    [InlineData("<PropertyGroup><AdditionalFileItemNames>$(AdditionalFileItemNames);SampleFiles</AdditionalFileItemNames></PropertyGroup>")]
    [InlineData("<ItemGroup><Part Include=\"Files\" /></ItemGroup><PropertyGroup><AdditionalFileItemNames>@(Part->'Sample%(Identity)')</AdditionalFileItemNames></PropertyGroup>")]
    public async Task a_target_that_sets_what_the_compiler_is_told_to_read_is_partial(string declaration)
    {
        using var project = await RestoredPackageProject.CreateAsync(targets:
            $"<Project>{declaration}<Target Name=\"SampleSet\" BeforeTargets=\"BeforeBuild\" Condition=\"'$(DesignTimeBuild)' != 'true'\"><PropertyGroup><SampleMode>real</SampleMode></PropertyGroup><ItemGroup><SampleFiles Include=\"Extra.txt\" /></ItemGroup></Target></Project>");

        var loaded = await project.LoadAsync();

        ShouldBePartialBecauseOf(loaded, project.TargetsPath);
    }

    // A real build runs these projects, or copies these files, before it compiles another project.
    [Theory]
    [InlineData("<ItemGroup><_MSBuildProjectReferenceExistent Include=\"$(MSBuildThisFileDirectory)generate.proj\" BuildReference=\"true\" /></ItemGroup>")]
    [InlineData("<ItemGroup><ProjectReferenceWithConfiguration Include=\"$(MSBuildThisFileDirectory)generate.proj\" BuildReference=\"false\" /></ItemGroup>")]
    [InlineData("<ItemDefinitionGroup><_MSBuildProjectReferenceExistent><Targets>Publish</Targets></_MSBuildProjectReferenceExistent></ItemDefinitionGroup>")]
    [InlineData("<ItemGroup><None Include=\"$(MSBuildThisFileFullPath)\" Link=\"../../../../Lib/Value.cs\" CopyToOutputDirectory=\"Always\" /></ItemGroup>")]
    [InlineData("<ItemGroup><None Include=\"$(MSBuildThisFileFullPath)\" Link=\"%2E%2E/Value.cs\" CopyToOutputDirectory=\"Always\" /></ItemGroup>")]
    [InlineData("<ItemGroup><ContentWithTargetPath Include=\"$(MSBuildThisFileFullPath)\" TargetPath=\"$(MSBuildProjectDirectory)/Value.cs\" CopyToOutputDirectory=\"Always\" /></ItemGroup>")]
    [InlineData("<ItemDefinitionGroup><None><Link>../Value.cs</Link></None></ItemDefinitionGroup>")]
    public async Task a_package_item_that_writes_outside_the_output_folder_is_partial(string content)
    {
        using var project = await RestoredPackageProject.CreateAsync(targets: $"<Project>{content}</Project>");

        var loaded = await project.LoadAsync();

        ShouldBePartialBecauseOf(loaded, project.TargetsPath);
    }

    [Fact]
    public async Task a_package_file_copied_into_the_output_folder_is_complete()
    {
        using var project = await RestoredPackageProject.CreateAsync(
            targets: "<Project><ItemGroup><None Include=\"$(MSBuildThisFileFullPath)\" Link=\"tools/Sample.txt\" CopyToOutputDirectory=\"Always\" /></ItemGroup></Project>");

        var loaded = await project.LoadAsync();

        ShouldBeComplete(loaded);
    }

    // The package never names the publish folder, but moves the folders the SDK builds it from.
    [Theory]
    [InlineData("<BaseOutputPath>$(MSBuildProjectDirectory)/../Lib/</BaseOutputPath>")]
    [InlineData("<UseArtifactsOutput>true</UseArtifactsOutput><_ArtifactsPathSetEarly>true</_ArtifactsPathSetEarly><ArtifactsPath>$(MSBuildProjectDirectory)/..</ArtifactsPath><ArtifactsPublishOutputName>Lib</ArtifactsPublishOutputName><IncludeProjectNameInArtifactsPaths>false</IncludeProjectNameInArtifactsPaths><ArtifactsPivots>.</ArtifactsPivots>")]
    public async Task a_coverage_copy_to_a_moved_publish_folder_is_partial(string properties)
    {
        using var project = await RestoredPackageProject.CreateAsync(
            props: $"<Project><PropertyGroup>{properties}</PropertyGroup></Project>",
            targets: OlderCodeCoverageTargets);

        var loaded = await project.LoadAsync();

        ShouldBePartialBecauseOf(loaded, project.TargetsPath);
    }

    [Theory]
    [InlineData("<BuildDependsOn>Publish;$(BuildDependsOn)</BuildDependsOn>")]
    [InlineData("<PrepareForBuildDependsOn>$(PrepareForBuildDependsOn);Publish</PrepareForBuildDependsOn>")]
    public async Task a_package_that_changes_which_targets_a_build_runs_is_partial(string property)
    {
        using var project = await RestoredPackageProject.CreateAsync(
            targets: $"<Project><PropertyGroup>{property}</PropertyGroup></Project>");

        var loaded = await project.LoadAsync();

        ShouldBePartialBecauseOf(loaded, project.TargetsPath);
    }

    [Fact]
    public async Task an_unknown_target_that_does_only_private_work_is_complete()
    {
        using var project = await RestoredPackageProject.CreateAsync(
            targets: "<Project DefaultTargets=\"Build\"><Target Name=\"SampleFirst\"><PropertyGroup><SampleNote>text</SampleNote></PropertyGroup></Target><Target Name=\"Sample\" BeforeTargets=\"BeforeBuild\" DependsOnTargets=\"SampleFirst\"><ItemGroup><SampleNotes Include=\"$(SampleNote)\" /></ItemGroup><Message Text=\"@(SampleNotes)\" /></Target></Project>");

        var loaded = await project.LoadAsync();

        ShouldBeComplete(loaded);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task a_missing_package_build_file_is_partial(bool declarePackage)
    {
        using var project = await RestoredPackageProject.CreateAsync(declarePackage: declarePackage);
        File.Delete(project.TargetsPath);

        var loaded = await project.LoadAsync();

        ShouldBePartialBecauseOf(loaded, project.TargetsPath);
    }

    [Fact]
    public async Task a_missing_package_is_partial()
    {
        using var project = await RestoredPackageProject.CreateAsync(declarePackage: false);
        Directory.Delete(project.PackageDirectory, recursive: true);

        var loaded = await project.LoadAsync();

        loaded.Completeness.State.ShouldBe(WorkspaceCompletenessState.Partial);
        InputSet(loaded).State.ShouldBe(SemanticInputState.Failed);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task a_package_build_file_that_changes_during_the_load_is_partial(bool outer)
    {
        using var project = await RestoredPackageProject.CreateAsync(
            outerTargets: outer ? RestoredPackageProject.InertTargets : null);
        var changedPath = outer ? project.OuterTargetsPath : project.TargetsPath;
        WorkspaceLoader.AfterDiscoveryOverride.Value = () => File.WriteAllTextAsync(
            changedPath,
            "<Project><PropertyGroup><SampleBuildLoaded>changed</SampleBuildLoaded></PropertyGroup></Project>");
        try
        {
            var loaded = await project.LoadAsync();

            loaded.Completeness.State.ShouldBe(WorkspaceCompletenessState.Partial);
            loaded.Completeness.Acquisition!.Diagnostics.ShouldContain(diagnostic =>
                diagnostic.Id == "acquisition.contradictory-fingerprint"
                && diagnostic.InputId == $"build:{changedPath}");
        }
        finally
        {
            WorkspaceLoader.AfterDiscoveryOverride.Value = null;
        }
    }

    [Fact]
    public async Task a_multi_targeting_project_with_inert_package_files_is_complete()
    {
        using var project = await RestoredPackageProject.CreateAsync(
            outerTargets: RestoredPackageProject.InertTargets);

        var loaded = await project.LoadAsync();

        ShouldBeComplete(loaded);
    }

    [Theory]
    [InlineData("<Target Name=\"AddSource\" BeforeTargets=\"BeforeBuild\"><ItemGroup><Compile Include=\"$(MSBuildThisFileDirectory)Extra.cs\" /></ItemGroup></Target>")]
    [InlineData("<Target Name=\"AddSource\" BeforeTargets=\"CoreCompile\" Condition=\"'$(DesignTimeBuild)' != 'true'\"><ItemGroup><Compile Include=\"$(MSBuildThisFileDirectory)Extra.cs\" /></ItemGroup></Target>")]
    [InlineData("<Target Name=\"AddSource\" BeforeTargets=\"BeforeBuild\"><WriteLinesToFile File=\"$(MSBuildProjectDirectory)/Extra.cs\" Lines=\"class Extra {}\" /></Target>")]
    [InlineData("<Target Name=\"AddSource\" BeforeTargets=\"BeforeBuild\"><Exec Command=\"generate\" /></Target>")]
    [InlineData("<Target Name=\"AddDefine\" BeforeTargets=\"BeforeBuild\"><PropertyGroup>" + Defines + "</PropertyGroup></Target>")]
    [InlineData("<Target Name=\"AddReference\" BeforeTargets=\"BeforeBuild\"><ItemGroup><ReferencePath Include=\"Other.dll\" /></ItemGroup></Target>")]
    [InlineData("<Target Name=\"AddReference\" BeforeTargets=\"BeforeBuild\"><CreateItem Include=\"Extra.cs\"><Output TaskParameter=\"Include\" ItemName=\"Compile\" /></CreateItem></Target>")]
    [InlineData("<PropertyGroup Condition=\"'$(DesignTimeBuild)' != 'true'\">" + Defines + "</PropertyGroup>")]
    [InlineData("<UsingTask TaskName=\"Sample.Generate\" AssemblyFile=\"Sample.dll\" />")]
    [InlineData("<PropertyGroup><PreBuildEvent>generate</PreBuildEvent></PropertyGroup>")]
    [InlineData("<Target Name=\"BeforeBuild\"><Message Text=\"replaced\" /></Target>")]
    public async Task package_targets_that_could_change_the_compilation_are_partial(string content)
    {
        using var project = await RestoredPackageProject.CreateAsync(
            targets: $"<Project>{content}</Project>");

        var loaded = await project.LoadAsync();

        ShouldBePartialBecauseOf(
            loaded,
            content.Contains("PreBuildEvent", StringComparison.Ordinal) ? project.ProjectPath : project.TargetsPath);
    }

    [Fact]
    public async Task an_outer_build_target_that_runs_a_command_is_partial()
    {
        using var project = await RestoredPackageProject.CreateAsync(
            outerTargets: "<Project><Target Name=\"Generate\" BeforeTargets=\"DispatchToInnerBuilds\"><Exec Command=\"generate\" /></Target></Project>");

        var loaded = await project.LoadAsync();

        ShouldBePartialBecauseOf(loaded, project.OuterTargetsPath);
    }

    [Theory]
    [InlineData("<Target Name=\"AddSource\" BeforeTargets=\"BeforeBuild\"><ItemGroup><Compile Include=\"../Extra.cs\" /></ItemGroup></Target>")]
    [InlineData("<Target Name=\"BeforeBuild\"><ItemGroup><Compile Include=\"../Extra.cs\" /></ItemGroup></Target>")]
    [InlineData("<PropertyGroup Condition=\"'$(DesignTimeBuild)' != 'true'\">" + Defines + "</PropertyGroup>")]
    public async Task an_authored_change_beside_harmless_package_files_is_partial(string projectXml)
    {
        using var project = await RestoredPackageProject.CreateAsync(projectXml: projectXml);

        var loaded = await project.LoadAsync();

        ShouldBePartialBecauseOf(loaded, project.ProjectPath);
    }

    [Fact]
    public async Task a_hyphenated_property_shared_between_package_files_is_partial()
    {
        using var project = await RestoredPackageProject.CreateAsync(
            props: "<Project><Target Name=\"SampleMode\" BeforeTargets=\"ResolvePackageAssets\"><PropertyGroup><Sample-Load>$(DesignTimeBuild)</Sample-Load></PropertyGroup></Target></Project>",
            targets: "<Project><Target Name=\"Trim\" AfterTargets=\"ResolvePackageDependenciesForBuild;ResolveNuGetPackageAssets\"><ItemGroup><Analyzer Remove=\"@(Analyzer)\" Condition=\"'$(Sample-Load)' == 'true'\" /></ItemGroup></Target></Project>");

        var loaded = await project.LoadAsync();

        ShouldBePartialBecauseOf(loaded, project.PropsPath);
    }

    [Theory]
    [InlineData("<PropertyGroup><PostBuildEvent>generate</PostBuildEvent></PropertyGroup>")]
    [InlineData("<ItemGroup><ProjectReference Include=\"../Lib/Lib.csproj\" ReferenceOutputAssembly=\"false\" AdditionalProperties=\"Flavor=X\" /></ItemGroup>")]
    [InlineData("<ItemGroup><ProjectReference Include=\"../Lib/Lib.csproj\" ReferenceOutputAssembly=\"false\" Targets=\"Compute%46ilesToPublish;Build\" /></ItemGroup>")]
    public async Task a_project_setting_that_only_a_real_build_applies_is_partial(string projectXml)
    {
        using var project = await RestoredPackageProject.CreateAsync(projectXml: projectXml);

        var loaded = await project.LoadAsync();

        ShouldBePartialBecauseOf(loaded, project.ProjectPath);
    }

    [Theory]
    [InlineData("<PropertyGroup Condition=\"'$(SolutionPath)' != '*Undefined*'\">" + Defines + "</PropertyGroup>")]
    [InlineData("<PropertyGroup Condition=\"'$(CurrentSolutionConfigurationContents)' != ''\">" + Defines + "</PropertyGroup>")]
    [InlineData("<PropertyGroup Condition=\"'$(DOTNET_CLI_TELEMETRY_SESSIONID)' != ''\">" + Defines + "</PropertyGroup>")]
    [InlineData("<PropertyGroup Condition=\"'$(EnableSourceLink)' == 'true'\">" + Defines + "</PropertyGroup>")]
    [InlineData("<PropertyGroup Condition=\"'$(MSBuildNodeCount)' != '1'\">" + Defines + "</PropertyGroup>")]
    [InlineData("<PropertyGroup Condition=\"'$(MSBuildStartupDirectory)' != ''\">" + Defines + "</PropertyGroup>")]
    [InlineData("<PropertyGroup Condition=\"'$(MSBUILD_EXE_PATH)' == ''\">" + Defines + "</PropertyGroup>")]
    [InlineData("<PropertyGroup Condition=\"!Exists('$(IntermediateOutputPath)marker')\">" + Defines + "</PropertyGroup>")]
    [InlineData("<PropertyGroup><SampleMode>$(DesignTimeBuild)<b /></SampleMode></PropertyGroup><PropertyGroup Condition=\"!$(SampleMode.StartsWith('true'))\">" + Defines + "</PropertyGroup>")]
    [InlineData("<PropertyGroup><SampleMode><b /><!--$(DesignTimeBuild)--></SampleMode></PropertyGroup><PropertyGroup Condition=\"!$(SampleMode.Contains('true'))\">" + Defines + "</PropertyGroup>")]
    [InlineData("<PropertyGroup><SampleMode><?x $(DesignTimeBuild)?></SampleMode></PropertyGroup><PropertyGroup Condition=\"!$(SampleMode.Contains('true'))\">" + Defines + "</PropertyGroup>")]
    [InlineData("<PropertyGroup><SampleMode>x<![CDATA[y]]><!--$(DesignTimeBuild)--></SampleMode></PropertyGroup><PropertyGroup Condition=\"!$(SampleMode.Contains('true'))\">" + Defines + "</PropertyGroup>")]
    [InlineData("<ItemDefinitionGroup><Compile><SampleMode><b /><!--$(DesignTimeBuild)--></SampleMode></Compile></ItemDefinitionGroup>")]
    [InlineData("<Target Name=\"Core%43ompile\"><Message Text=\"replaced\" /></Target>")]
    [InlineData("<Target Name=\"Mode\"><PropertyGroup><SampleLoad>$(DesignTimeBuild)</SampleLoad></PropertyGroup></Target><Target Name=\"Trim\" AfterTargets=\"ResolvePackageDependenciesForBuild;ResolveNuGetPackageAssets\" DependsOnTargets=\"Mode\"><ItemGroup><Analyzer Remove=\"@(Analyzer)\" Condition=\"'$(SampleLoad)' == 'true'\" /></ItemGroup></Target>")]
    [InlineData("<Target Name=\"Map\" BeforeTargets=\"CoreCompile\"><MSBuild Projects=\"$(MSBuildThisFileDirectory)generate.proj\" Targets=\"CoverletGetPathMap\"><Output TaskParameter=\"TargetOutputs\" ItemName=\"SampleMapped\" /></MSBuild></Target>")]
    public async Task package_files_that_can_tell_a_real_build_from_a_load_are_partial(string content)
    {
        using var project = await RestoredPackageProject.CreateAsync(targets: $"<Project>{content}</Project>");

        var loaded = await project.LoadAsync();

        ShouldBePartialBecauseOf(loaded, project.TargetsPath);
    }

    [Fact]
    public async Task a_package_file_that_reads_the_environment_is_partial()
    {
        using var project = await RestoredPackageProject.CreateAsync(
            targets: "<Project><PropertyGroup Condition=\"'$([System.Environment]::GetEnvironmentVariable('DOTNET_HOST_PATH'))' != ''\">"
                     + Defines + "</PropertyGroup></Project>");

        var loaded = await project.LoadAsync();

        loaded.Completeness.State.ShouldBe(WorkspaceCompletenessState.Partial);
        InputSet(loaded).State.ShouldBe(SemanticInputState.Failed);
    }

    [Fact]
    public async Task centrally_managed_versions_that_match_the_restore_are_complete()
    {
        using var project = await RestoredPackageProject.CreateAsync(centralVersions: true);

        var loaded = await project.LoadAsync();

        ShouldBeComplete(loaded);
    }

    [Fact]
    public async Task a_central_version_changed_since_the_restore_is_partial()
    {
        using var project = await RestoredPackageProject.CreateAsync(centralVersions: true);
        await ReplaceAsync(project.CentralVersionsPath, "Version=\"1.0.0\"", "Version=\"2.0.0\"");

        var loaded = await project.LoadAsync();

        ShouldBePartialBecauseOf(loaded, project.ProjectPath);
    }

    [Theory]
    [InlineData("Version=\"1.0.0\"", "Version=\"[2.0.0,3.0.0)\"")]
    [InlineData("Version=\"1.0.0\"", "Version=\"1.0.0\" ExcludeAssets=\"build\"")]
    [InlineData("Version=\"1.0.0\"", "Version=\"1.0.0\" PrivateAssets=\"none\"")]
    [InlineData("<PackageReference Include=\"Sample.Build\" Version=\"1.0.0\" />", "")]
    public async Task a_package_reference_changed_since_the_restore_is_partial(string restored, string changed)
    {
        using var project = await RestoredPackageProject.CreateAsync();
        await ReplaceAsync(project.ProjectPath, restored, changed);

        var loaded = await project.LoadAsync();

        ShouldBePartialBecauseOf(loaded, project.ProjectPath);
    }

    [Theory]
    [InlineData("1.0")]
    [InlineData("1.0.0.0")]
    [InlineData("[1.0.0, )")]
    public async Task another_spelling_of_the_restored_version_is_complete(string version)
    {
        using var project = await RestoredPackageProject.CreateAsync();
        await ReplaceAsync(project.ProjectPath, "Version=\"1.0.0\"", $"VersionOverride=\"{version}\"");

        var loaded = await project.LoadAsync();

        InputSet(loaded).State.ShouldNotBe(SemanticInputState.Failed, InputSet(loaded).Detail);
    }

    [Fact]
    public async Task a_restored_build_file_the_project_does_not_import_is_partial()
    {
        using var project = await RestoredPackageProject.CreateAsync();
        File.Delete(project.GeneratedPropsPath);

        var loaded = await project.LoadAsync();

        ShouldBePartialBecauseOf(loaded, project.PropsPath);
    }

    [Theory]
    [InlineData("Directory.Build.rsp", "-p:Extra=true", false)]
    [InlineData("Directory.Build.rsp", "# only a comment", true)]
    [InlineData("MSBuild.rsp", "-p:Extra=true", false)]
    [InlineData("MSBuild.rsp", "# only a comment", true)]
    public async Task a_response_file_with_options_is_partial(string name, string content, bool complete)
    {
        using var project = await RestoredPackageProject.CreateAsync();
        var path = Path.Combine(project.RootDir, name);
        await File.WriteAllTextAsync(path, content);

        var loaded = await project.LoadAsync();

        if (complete)
            ShouldBeComplete(loaded);
        else
            ShouldBePartialBecauseOf(loaded, path);
    }

    [Theory]
    [InlineData("-p:Extra=true", true)]
    [InlineData("# only a comment", false)]
    public async Task a_response_file_beside_msbuild_is_a_doubt_when_it_has_options(string content, bool doubted)
    {
        using var project = await RestoredPackageProject.CreateAsync();
        // The load registers MSBuild, which the evaluation below needs.
        await project.LoadAsync();
        var toolsPath = Directory.CreateDirectory(Path.Combine(project.RootDir, "tools")).FullName;
        var path = Path.Combine(toolsPath, "MSBuild.rsp");
        await File.WriteAllTextAsync(path, content);

        DoubtsWithTools(toolsPath, project.ProjectPath).ContainsKey(path).ShouldBe(doubted);
    }

    [Theory]
    [InlineData("Debug|Any CPU.ActiveCfg = Debug|Any CPU", "Debug|Any CPU.ActiveCfg = Release|Any CPU")]
    [InlineData("Debug|Any CPU", "Release|Any CPU")]
    [InlineData("Debug|Any CPU = Debug|Any CPU", "Release|Any CPU = Release|Any CPU")]
    public async Task a_solution_that_builds_another_configuration_is_partial(string mapped, string changed)
    {
        using var project = await RestoredPackageProject.CreateAsync();
        await ReplaceAsync(project.SolutionPath, mapped, changed);

        var loaded = await project.LoadAsync();

        ShouldBePartialBecauseOf(loaded, project.SolutionPath);
    }

    [Theory]
    [InlineData("<Project Path=\"App.csproj\" />", false)]
    [InlineData("<Project Path=\"App.csproj\"><Build Project=\"false\" /></Project>", false)]
    [InlineData("<Project Path=\"App.csproj\"><BuildType Solution=\"Release|*\" Project=\"Debug\" /></Project>", false)]
    [InlineData("<Project Path=\"App.csproj\"><Platform Solution=\"*|x64\" Project=\"x64\" /></Project>", false)]
    [InlineData("<Project Path=\"App.csproj\"><BuildType Solution=\"Debug|*\" Project=\"Release\" /></Project>", true)]
    [InlineData("<Project Path=\"App.csproj\"><BuildType Project=\"Release\" /></Project>", true)]
    [InlineData("<Project Path=\"App.csproj\"><Platform Project=\"x64\" /></Project>", false)]
    [InlineData("<Project Path=\"App.csproj\"><Platform Project=\"x64\" /></Project><Project Path=\"Lib.csproj\" />", true)]
    [InlineData("<Configurations><BuildType Name=\"Release\" /></Configurations><Project Path=\"App.csproj\" />", true)]
    [InlineData("<Configurations><BuildType Name=\"Release\" /><BuildType Name=\"Debug\" /></Configurations><Project Path=\"App.csproj\" />", false)]
    public async Task an_xml_solution_shows_whether_it_maps_the_debug_configuration(string content, bool maps)
    {
        using var files = new WorkspaceLoaderTestProject();
        var path = Path.Combine(files.RootDir, "Sample.slnx");
        File.WriteAllText(path, $"<Solution>{content}</Solution>");

        var build = await SolutionBuild.ReadAsync(path, "Debug", null, CancellationToken.None);

        build.IsReadable.ShouldBeTrue();
        build.ChangesConfiguration.ShouldBe(maps);
    }

    [Theory]
    [InlineData("<Solution><Project")]
    [InlineData("<Solution><Project Path=\"App.csproj\" /><Project Path=\"App.csproj\" /></Solution>")]
    [InlineData("<Solution><Project Path=\"App.csproj\"><Build Project=\"maybe\" /></Project></Solution>")]
    [InlineData("<Project />")]
    [InlineData("")]
    public async Task an_xml_solution_that_is_not_valid_is_not_readable(string content)
    {
        using var files = new WorkspaceLoaderTestProject();
        var path = Path.Combine(files.RootDir, "Sample.slnx");
        await File.WriteAllTextAsync(path, content);

        (await SolutionBuild.ReadAsync(path, "Debug", null, CancellationToken.None)).IsReadable.ShouldBeFalse();
    }

    [Theory]
    [InlineData("debug", "Debug")]
    [InlineData("Debug", "debug")]
    public async Task a_project_is_built_with_the_configuration_name_as_the_solution_spells_it(
        string declared, string requested)
    {
        using var files = new WorkspaceLoaderTestProject();
        var path = Path.Combine(files.RootDir, "Sample.slnx");
        await File.WriteAllTextAsync(path,
            $"<Solution><Configurations><BuildType Name=\"{declared}\" /></Configurations><Project Path=\"App.csproj\" /></Solution>");

        var build = await SolutionBuild.ReadAsync(path, requested, null, CancellationToken.None);

        build.PropertiesFor(Path.Combine(files.RootDir, "App.csproj"), new Dictionary<string, string>())["Configuration"]
            .ShouldBe(declared);
    }

    [Theory]
    [InlineData(null, "AnyCPU")]
    [InlineData("x64", "x64")]
    [InlineData("ARM64", "AnyCPU")]
    public async Task a_load_uses_the_platform_that_the_environment_selects_in_the_solution(string? requested, string expected)
    {
        using var files = new WorkspaceLoaderTestProject();
        var path = Path.Combine(files.RootDir, "Sample.slnx");
        File.WriteAllText(path,
            "<Solution><Configurations><Platform Name=\"Any CPU\" /><Platform Name=\"x64\" /></Configurations>"
            + "<Project Path=\"App.csproj\"><Platform Solution=\"*|x64\" Project=\"x64\" /></Project></Solution>");

        var build = await SolutionBuild.ReadAsync(path, "Debug", requested, CancellationToken.None);

        build.Platform.ShouldBe(expected);
        build.ChangesConfiguration.ShouldBeFalse();
    }

    [Fact]
    public async Task a_complete_workspace_that_is_not_reusable_is_loaded_again()
    {
        using var project = await RestoredPackageProject.CreateAsync();
        using var trust = RepositoryTrustContext.UseExplicitTrust(project.RootDir);
        using var loader = new WorkspaceLoader();
        var telemetry = new RecordingTelemetry();
        using IDisposable cacheLifetime = new ReadOnlyWorkspaceSessionCache(
            loader,
            WorkspaceInputFingerprint.CreateForAcquisition("registered"),
            telemetry);
        var cache = (ReadOnlyWorkspaceSessionCache)cacheLifetime;

        using var first = await cache.AcquireAsync(project.SolutionPath);
        using var second = await cache.AcquireAsync(project.SolutionPath);

        first.Completeness.State.ShouldBe(WorkspaceCompletenessState.Complete);
        second.Completeness.State.ShouldBe(WorkspaceCompletenessState.Complete);
        telemetry.Kinds.ShouldBe([WorkspaceCacheEventKind.Load, WorkspaceCacheEventKind.Refresh]);
    }

    // Kept apart so that the MSBuild types load after MSBuild is registered.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static IReadOnlyDictionary<string, string> DoubtsWithTools(string toolsPath, string projectPath)
    {
        using var collection = new ProjectCollection();
        collection.AddToolset(new Toolset(collection.DefaultToolsVersion, toolsPath, collection, null));
        var root = ProjectRootElement.Create(collection);
        root.FullPath = projectPath;
        var files = new PackageBuildFiles();
        files.Observe(new Project(root, null, null, collection));
        return files.Doubts;
    }

    private static async Task<RestoredPackageProject> CreateWithEntryPointAsync(string targets)
    {
        var project = await RestoredPackageProject.CreateAsync(targets: targets);
        await File.WriteAllTextAsync(
            Path.Combine(Path.GetDirectoryName(project.TargetsPath)!, "Microsoft.NET.Test.Sdk.Program.cs"),
            "class AutoGeneratedProgram { static void Main(string[] args) { } }");
        return project;
    }

    private static async Task ReplaceAsync(string path, string old, string replacement)
    {
        var text = await File.ReadAllTextAsync(path);
        text.ShouldContain(old);
        await File.WriteAllTextAsync(path, text.Replace(old, replacement, StringComparison.Ordinal));
    }

    private static SemanticInputOutcome InputSet(WorkspaceLoadResult loaded) =>
        loaded.Completeness.Acquisition.ShouldNotBeNull().Outcomes
            .Single(outcome => outcome.InputId == InputSetId);

    private static void ShouldBeComplete(WorkspaceLoadResult loaded) =>
        loaded.Completeness.State.ShouldBe(
            WorkspaceCompletenessState.Complete,
            string.Join(Environment.NewLine, loaded.Completeness.Diagnostics.Append(InputSet(loaded).Detail)));

    private static void ShouldBePartialBecauseOf(WorkspaceLoadResult loaded, string path)
    {
        loaded.Completeness.State.ShouldBe(WorkspaceCompletenessState.Partial);
        InputSet(loaded).State.ShouldBe(SemanticInputState.Failed);
        InputSet(loaded).Detail.ShouldNotBeNull().ShouldContain($"{Path.GetFileName(path)} (");
    }

    private sealed class RecordingTelemetry : IWorkspaceCacheTelemetry
    {
        internal List<WorkspaceCacheEventKind> Kinds { get; } = [];

        public void Record(WorkspaceCacheEvent cacheEvent)
        {
            if (cacheEvent.Kind != WorkspaceCacheEventKind.Dispose)
                Kinds.Add(cacheEvent.Kind);
        }
    }
}
