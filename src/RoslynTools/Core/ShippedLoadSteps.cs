using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace RoslynTools.Core;

/// <summary>What must hold before a shipped step that a load runs can be trusted to repeat its result.</summary>
internal sealed record ShippedLoadStep(string Shape)
{
    private readonly Regex _shape = BuildFileInertness.Shape(Shape);

    /// <summary>The tasks the step runs from its own package.</summary>
    internal IReadOnlyCollection<string> Tasks { get; init; } = [];

    /// <summary>The file that holds those tasks, as the package writes it.</summary>
    internal string? TaskAssembly { get; init; }

    /// <summary>A folder beside the build file whose files the step chooses from.</summary>
    internal string? Folder { get; init; }

    /// <summary>Properties that must be a plain part of a file name. NAME stands for the package's name.</summary>
    internal IReadOnlyCollection<string> PlainNames { get; init; } = [];

    /// <summary>Properties that only the step itself may set. NAME stands for the package's name.</summary>
    internal IReadOnlyCollection<string> UnsetNames { get; init; } = [];

    /// <summary>The property that names the target the step asks of a referenced project.</summary>
    internal string? CalledTargetProperty { get; init; }

    internal bool Matches(string canonical) => _shape.IsMatch(canonical);

    /// <summary>Gives the package name that a matching step uses in its own names.</summary>
    internal string PackageName(XElement target) =>
        _shape.Match(BuildFileInertness.Canonical([target])).Groups["name"].Value;

    internal static string NameFor(string package, string name) =>
        name.Replace("NAME", package, StringComparison.Ordinal);
}

/// <summary>
///     Steps that widely used packages add to a load, and that <see cref="LoadTargets" /> could not
///     accept part by part because they write a file, run a task of their own or look for a file. Each is
///     accepted only as a whole.
/// </summary>
internal static class ShippedLoadSteps
{
    /// <summary>The SDK tasks that the steps use.</summary>
    internal static readonly string[] BuiltInTasks = ["Hash", "WriteLinesToFile", "MSBuild"];

    private const string TestingPlatformAssembly =
        "$(MicrosoftTestingPlatformMSBuildTaskFolder)Microsoft.Testing.Platform.MSBuild.dll";

    private static readonly string[] TestingPlatformTasks =
        ["TestingPlatformEntryPointTask", "TestingPlatformSelfRegisteredExtensions"];

    private static readonly ShippedLoadStep[] Steps =
    [
        // Microsoft.Testing.Platform.MSBuild 2.0.2 and 2.1.0. Both write source that depends only on the
        // root namespace, the language and the registered hooks, and use a file to notice a change of those.
        TestingPlatformInputs("GenerateTestingPlatformEntryPoint", "gentestingplatformentrypointinputcache"),
        TestingPlatformInputs("GenerateSelfRegisteredExtensions", "genautoregisteredextensionsinputcache"),
        TestingPlatform(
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
            """),
        TestingPlatform(
            """
            <Target Name="_GenerateSelfRegisteredExtensions"
                    Inputs="@(GenerateSelfRegisteredExtensionsInputsCacheFilePath)" Outputs="$(_SelfRegisteredExtensionsSourcePath)"
                    Condition=" '$(GenerateSelfRegisteredExtensions)' == 'true' ">
              <TestingPlatformSelfRegisteredExtensions SelfRegisteredExtensionsSourcePath="$(_SelfRegisteredExtensionsSourcePath)"
                                                       SelfRegisteredExtensionsBuilderHook="@(TestingPlatformBuilderHook)"
                                                       RootNamespace="$(RootNamespace)"
                                                       Language="$(Language)">
                <Output TaskParameter="SelfRegisteredExtensionsGeneratedFilePath" PropertyName="SelfRegisteredExtensionsGeneratedFilePath" />
              </TestingPlatformSelfRegisteredExtensions>
              <ItemGroup>
                <FileWrites Include="$(_SelfRegisteredExtensionsSourcePath)" />
              </ItemGroup>
            </Target>
            """),
        // Microsoft.Testing.Extensions.CodeCoverage 18.1.0 and 18.4.1. What it reads from referenced
        // projects goes only into a file in the output folder.
        new ShippedLoadStep(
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
            """)
        {
            CalledTargetProperty = "_msCoverageExtensionSourceRootTargetName"
        },
        // The packages built from the Roslyn analyzers repository, such as Microsoft.CodeAnalysis.BannedApiAnalyzers
        // 3.3.4. They choose one file from their own folder. NAME is the package's name without dots.
        new ShippedLoadStep(
            """
            <Target Name="AddGlobalAnalyzerConfigForPackage_NAME" BeforeTargets="CoreCompile" Condition="'$(SkipGlobalAnalyzerConfigForPackage)' != 'true'">
              <PropertyGroup>
                <_GlobalAnalyzerConfigAnalysisMode_NAME>$(AnalysisLevelSuffix)</_GlobalAnalyzerConfigAnalysisMode_NAME>
                <_GlobalAnalyzerConfigAnalysisMode_NAME Condition="'$(_GlobalAnalyzerConfigAnalysisMode_NAME)' == ''">$(AnalysisMode)</_GlobalAnalyzerConfigAnalysisMode_NAME>
                <_GlobalAnalyzerConfigAnalysisMode_NAME Condition="'$(_GlobalAnalyzerConfigAnalysisMode_NAME)' == 'AllEnabledByDefault'">All</_GlobalAnalyzerConfigAnalysisMode_NAME>
                <_GlobalAnalyzerConfigAnalysisMode_NAME Condition="'$(_GlobalAnalyzerConfigAnalysisMode_NAME)' == 'AllDisabledByDefault'">None</_GlobalAnalyzerConfigAnalysisMode_NAME>
                <_GlobalAnalyzerConfigAnalysisMode_NAME Condition="'$(_GlobalAnalyzerConfigAnalysisMode_NAME)' == ''">Default</_GlobalAnalyzerConfigAnalysisMode_NAME>
                <EffectiveCodeAnalysisTreatWarningsAsErrors Condition="'$(EffectiveCodeAnalysisTreatWarningsAsErrors)' == ''">$(CodeAnalysisTreatWarningsAsErrors)</EffectiveCodeAnalysisTreatWarningsAsErrors>
                <_GlobalAnalyzerConfigFileName_NAME_WarnAsErrorSuffix Condition="'$(EffectiveCodeAnalysisTreatWarningsAsErrors)' == 'true'">_warnaserror</_GlobalAnalyzerConfigFileName_NAME_WarnAsErrorSuffix>
                <_GlobalAnalyzerConfigFileName_NAME Condition="'$(NAMERulesVersion)' != ''">AnalysisLevel_$(NAMERulesVersion.Replace(".","_"))_$(_GlobalAnalyzerConfigAnalysisMode_NAME)$(_GlobalAnalyzerConfigFileName_NAME_WarnAsErrorSuffix).globalconfig</_GlobalAnalyzerConfigFileName_NAME>
                <_GlobalAnalyzerConfigFileName_NAME>$(_GlobalAnalyzerConfigFileName_NAME.ToLowerInvariant())</_GlobalAnalyzerConfigFileName_NAME>
                <_GlobalAnalyzerConfigDir_NAME Condition="'$(_GlobalAnalyzerConfigDir_NAME)' == ''">$(MSBuildThisFileDirectory)config</_GlobalAnalyzerConfigDir_NAME>
                <_GlobalAnalyzerConfigFile_NAME Condition="'$(_GlobalAnalyzerConfigFileName_NAME)' != ''">$(_GlobalAnalyzerConfigDir_NAME)\$(_GlobalAnalyzerConfigFileName_NAME)</_GlobalAnalyzerConfigFile_NAME>
              </PropertyGroup>
              <ItemGroup Condition="Exists('$(_GlobalAnalyzerConfigFile_NAME)')">
                <EditorConfigFiles Include="$(_GlobalAnalyzerConfigFile_NAME)" />
              </ItemGroup>
            </Target>
            """)
        {
            Folder = "config",
            PlainNames = ["AnalysisLevelSuffix", "AnalysisMode", "NAMERulesVersion"],
            UnsetNames =
            [
                "_GlobalAnalyzerConfigAnalysisMode_NAME", "_GlobalAnalyzerConfigFileName_NAME_WarnAsErrorSuffix",
                "_GlobalAnalyzerConfigFileName_NAME", "_GlobalAnalyzerConfigDir_NAME", "_GlobalAnalyzerConfigFile_NAME"
            ]
        }
    ];

    /// <summary>Gives the shipped step that a target is, or null.</summary>
    internal static ShippedLoadStep? Find(XElement target)
    {
        if (target.Parent != target.Document?.Root)
            return null;
        var canonical = BuildFileInertness.Canonical([target]);
        return Steps.FirstOrDefault(step => step.Matches(canonical));
    }

    private static ShippedLoadStep TestingPlatform(string shape) => new(shape)
    {
        Tasks = TestingPlatformTasks,
        TaskAssembly = TestingPlatformAssembly
    };

    private static ShippedLoadStep TestingPlatformInputs(string step, string cacheFile) => TestingPlatform(
        $"""
         <Target Name="_{step}FileInputCache" DependsOnTargets="_Calculate{step}">
           <PropertyGroup>
             <_{step}InputsCachFilePath>$(IntermediateOutputPath)$(MSBuildProjectName).{cacheFile}.cache</_{step}InputsCachFilePath>
             <_{step}InputsCachFilePath>$([MSBuild]::NormalizePath($(MSBuildProjectDirectory), $(_{step}InputsCachFilePath)))</_{step}InputsCachFilePath>
           </PropertyGroup>
           <ItemGroup>
             <_{step}InputsCacheToHash Include="@(TestingPlatformBuilderHook)" />
             <_{step}InputsCacheToHash Include="$(RootNamespace)" />
             <_{step}InputsCacheToHash Include="$({step})" />
             <{step}InputsCacheFilePath Include="$(_{step}InputsCachFilePath)" />
           </ItemGroup>
           <Hash ItemsToHash="@(_{step}InputsCacheToHash)">
             <Output TaskParameter="HashResult" PropertyName="_{step}InputsCache" />
           </Hash>
           <WriteLinesToFile Lines="$(_{step}InputsCache)" File="$(_{step}InputsCachFilePath)" Overwrite="true" WriteOnlyWhenDifferent="true" />
           <ItemGroup>
             <FileWrites Include="$(_{step}InputsCachFilePath)" />
           </ItemGroup>
         </Target>
         """);
}
