using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace RoslynTools.Core;

/// <summary>
///     The build steps that coverlet.collector and Microsoft.CodeCoverage ship. They copy files, write
///     one file and run a target of the referenced projects, so each is accepted only as a whole:
///     its schedule, its condition and everything in it.
/// </summary>
internal static class ShippedCoverageSteps
{
    private const string PublishTarget = "ComputeFilesToPublish";

    // Other files use these as well. Only cleaning, publishing and running tests read them.
    private static readonly HashSet<string> SharedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "FileWrites", "ResolvedFileToPublish", "WasmAssembliesToBundle", "VSTestTestAdapterPath"
    };

    // Set when the project is evaluated, to choose the target that returns the source roots.
    private static readonly Regex[] SourceRootProperties =
    [
        // coverlet.collector; VERSION is 3.1.300 in 6.0.0 and 8.0.100 in 10.0.0 and 10.1.1.
        BuildFileInertness.Shape(
            """
            <PropertyGroup>
              <_CoverletSdkNETCoreSdkVersion>$(NETCoreSdkVersion)</_CoverletSdkNETCoreSdkVersion>
              <_CoverletSdkNETCoreSdkVersion Condition="$(_CoverletSdkNETCoreSdkVersion.Contains('-'))">$(_CoverletSdkNETCoreSdkVersion.Split('-')[0])</_CoverletSdkNETCoreSdkVersion>
              <_CoverletSdkMinVersionWithDependencyTarget>VERSION</_CoverletSdkMinVersionWithDependencyTarget>
              <_CoverletSourceRootTargetName>CoverletGetPathMap</_CoverletSourceRootTargetName>
              <_CoverletSourceRootTargetName Condition="'$([System.Version]::Parse($(_CoverletSdkNETCoreSdkVersion)).CompareTo($([System.Version]::Parse($(_CoverletSdkMinVersionWithDependencyTarget)))))' &gt;= '0' ">InitializeSourceRootMappedPaths</_CoverletSourceRootTargetName>
            </PropertyGroup>
            """),
        // Microsoft.CodeCoverage since 18.4.0.
        BuildFileInertness.Shape(
            """
            <PropertyGroup Condition="'$(NETCoreSdkVersion)' != '' and '$(DisableMsCoverageReferencedPathMaps)' != 'true'">
              <_msCoverageSdkNETCoreSdkVersion>$(NETCoreSdkVersion)</_msCoverageSdkNETCoreSdkVersion>
              <_msCoverageSdkNETCoreSdkVersion Condition="$(_msCoverageSdkNETCoreSdkVersion.Contains('-'))">$(_msCoverageSdkNETCoreSdkVersion.Split('-')[0])</_msCoverageSdkNETCoreSdkVersion>
              <_msCoverageSdkMinVersionWithDependencyTarget>VERSION</_msCoverageSdkMinVersionWithDependencyTarget>
              <_msCoverageSourceRootTargetName>MsCoverageGetPathMap</_msCoverageSourceRootTargetName>
              <_msCoverageSourceRootTargetName Condition="'$([System.Version]::Parse($(_msCoverageSdkNETCoreSdkVersion)).CompareTo($([System.Version]::Parse($(_msCoverageSdkMinVersionWithDependencyTarget)))))' &gt;= '0' ">InitializeSourceRootMappedPaths</_msCoverageSourceRootTargetName>
            </PropertyGroup>
            """)
    ];

    private static readonly Regex[] Targets =
    [
        // coverlet.collector 6.0.0.
        BuildFileInertness.Shape(
            """
            <Target Name="CopyCoverletDataCollectorFiles" AfterTargets="ComputeFilesToPublish">
              <ItemGroup>
                <CoverletDataCollectorFiles Include="$(MSBuildThisFileDirectory)\*.*" />
                <CoverletDataCollectorFiles Remove="@(ResolvedFileToPublish->'$(MSBuildThisFileDirectory)%(Filename)%(Extension)')" />
              </ItemGroup>
              <Copy SourceFiles="@(CoverletDataCollectorFiles)" DestinationFolder="$(PublishDir)%(RecursiveDir)" />
            </Target>
            """),
        // coverlet.collector 10.0.0 and 10.1.1.
        BuildFileInertness.Shape(
            """
            <Target Name="CopyCoverletDataCollectorFiles" AfterTargets="ComputeFilesToPublish">
              <ItemGroup>
                <CoverletDataCollectorFiles Include="$(MSBuildThisFileDirectory)\**\*.*" />
                <CoverletDataCollectorFiles Remove="@(ResolvedFileToPublish->'$(MSBuildThisFileDirectory)%(Filename)%(Extension)')" />
              </ItemGroup>
              <Copy SourceFiles="@(CoverletDataCollectorFiles)" DestinationFolder="$(PublishDir)%(RecursiveDir)" />
            </Target>
            """),
        BuildFileInertness.Shape(
            """
            <Target Name="SetXPlatDataCollectorPath" BeforeTargets="VSTest">
              <PropertyGroup>
                <VSTestTestAdapterPath>$(VSTestTestAdapterPath);$(MSBuildThisFileDirectory)</VSTestTestAdapterPath>
              </PropertyGroup>
            </Target>
            """),
        BuildFileInertness.Shape(
            """
            <Target Name="ReferencedPathMaps" BeforeTargets="CoreCompile" DependsOnTargets="ResolveProjectReferences">
              <MSBuild Projects="@(AnnotatedProjects->'%(FullPath)')"
                       Targets="$(_CoverletSourceRootTargetName)"
                       Properties="TargetFramework=%(AnnotatedProjects.NearestTargetFramework)"
                       SkipNonexistentTargets="true">
                <Output TaskParameter="TargetOutputs" ItemName="_LocalTopLevelSourceRoot" />
              </MSBuild>
              <ItemGroup>
                <_byProject Include="@(_LocalTopLevelSourceRoot->'%(MSBuildSourceProjectFile)')" OriginalPath="%(Identity)" />
                <_mapping Include="@(_byProject->'%(Identity)|%(OriginalPath)=%(MappedPath)')" />
              </ItemGroup>
              <PropertyGroup>
                <_sourceRootMappingFilePath>$([MSBuild]::EnsureTrailingSlash('$(OutputPath)'))CoverletSourceRootsMapping_$(AssemblyName)</_sourceRootMappingFilePath>
              </PropertyGroup>
              <WriteLinesToFile File="$(_sourceRootMappingFilePath)" Lines="@(_mapping)" Overwrite="true"
                                Encoding="Unicode" Condition="'@(_mapping)'!=''" WriteOnlyWhenDifferent="true" />
              <ItemGroup>
                <FileWrites Include="$(_sourceRootMappingFilePath)" Condition="'@(_mapping)'!=''" />
              </ItemGroup>
            </Target>
            """),
        // Microsoft.CodeCoverage 17.8.0 and 18.4.0.
        BuildFileInertness.Shape(
            """
            <Target Name="CopyTraceDataCollectorArtifacts" AfterTargets="ComputeFilesToPublish">
              <ItemGroup>
                <TraceDataCollectorArtifacts Include="$(MSBuildThisFileDirectory)\**\*.*" />
              </ItemGroup>
              <Copy SourceFiles="@(TraceDataCollectorArtifacts)" DestinationFolder="$(PublishDir)%(RecursiveDir)" />
            </Target>
            """),
        // Microsoft.CodeCoverage 18.11.0 and 18.12.0.
        BuildFileInertness.Shape(
            """
            <Target Name="CopyTraceDataCollectorArtifacts" AfterTargets="ComputeFilesToPublish">
              <ItemGroup>
                <TraceDataCollectorArtifacts Include="$(MSBuildThisFileDirectory)\**\*.*" />
                <ResolvedFileToPublish Include="@(TraceDataCollectorArtifacts)">
                  <RelativePath>Microsoft.CodeCoverage/%(RecursiveDir)%(Filename)%(Extension)</RelativePath>
                  <CopyToPublishDirectory>Always</CopyToPublishDirectory>
                  <ExcludeFromSingleFile>true</ExcludeFromSingleFile>
                </ResolvedFileToPublish>
              </ItemGroup>
            </Target>
            """),
        BuildFileInertness.Shape(
            """
            <Target Name="ExcludeTraceDataCollectorArtifactsFromWasmBundle" AfterTargets="_GetDefaultWasmAssembliesToBundle">
              <ItemGroup>
                <WasmAssembliesToBundle Remove="$([MSBuild]::EnsureTrailingSlash('$(PublishDir)'))Microsoft.CodeCoverage/**/*.dll" />
              </ItemGroup>
            </Target>
            """),
        // Microsoft.CodeCoverage 18.4.0.
        BuildFileInertness.Shape(MicrosoftPathMaps("", "")),
        // Microsoft.CodeCoverage 18.11.0 and 18.12.0.
        BuildFileInertness.Shape(MicrosoftPathMaps(" and '$(DesignTimeBuild)' != 'true'", "BuildInParallel=\"true\""))
    ];

    internal static bool IsTarget(XElement element) =>
        BuildFileInertness.HasName(element, "Target") && IsShipped(element, Targets);

    /// <summary>True for a shipped target, and for the shipped properties that one of them reads.</summary>
    internal static bool IsStep(XElement element) =>
        IsTarget(element)
        || (BuildFileInertness.HasName(element, "PropertyGroup") && IsShipped(element, SourceRootProperties));

    /// <summary>Gives the property that names the target a shipped step runs, or null when it runs none.</summary>
    internal static string? SourceRootTarget(XElement target) => target.Elements()
        .Where(step => BuildFileInertness.HasName(step, "MSBuild"))
        .Select(step => (string?)step.Attribute("Targets"))
        .FirstOrDefault();

    /// <summary>Gives the names that nothing but the shipped steps may mention.</summary>
    internal static IEnumerable<string> ReservedNames(XElement target)
    {
        var assigned = target.Elements()
            .Where(step => step.Name.LocalName is "ItemGroup" or "PropertyGroup")
            .SelectMany(group => group.Elements())
            .Select(element => element.Name.LocalName)
            .Concat(target.Descendants().Where(element => element.Name.LocalName == "Output")
                .Select(output => (string)output.Attribute("ItemName")!))
            .Where(name => !SharedNames.Contains(name));
        return assigned.Append((string)target.Attribute("Name")!);
    }

    /// <summary>True for a step that puts files in the publish folder.</summary>
    internal static bool RunsAfterPublish(XElement target) =>
        (string?)target.Attribute("AfterTargets") == PublishTarget;

    /// <summary>Gives the SDK names a shipped step relies on, which no other file outside the SDK may mention.</summary>
    internal static IEnumerable<string> RequiredSdkNames(XElement target)
    {
        if (RunsAfterPublish(target))
        {
            yield return PublishTarget;
            // The publish folder must stay where the SDK puts it, or the copies could replace source.
            yield return "PublishDir";
            yield return "PublishDirName";
        }

        if (SourceRootTarget(target) is { } sourceRootTarget)
        {
            yield return "AnnotatedProjects";
            yield return sourceRootTarget.Trim('$', '(', ')');
        }
    }

    private static bool IsShipped(XElement element, Regex[] shapes)
    {
        if (element.Parent != element.Document?.Root)
        {
            return false;
        }

        var canonical = BuildFileInertness.Canonical([element]);
        return shapes.Any(shape => shape.IsMatch(canonical));
    }

    private static string MicrosoftPathMaps(string condition, string parallel) =>
        $"""
         <Target Name="MsCoverageReferencedPathMaps" BeforeTargets="CoreCompile" DependsOnTargets="ResolveProjectReferences"
                 Condition="'$(NETCoreSdkVersion)' != '' and '$(DisableMsCoverageReferencedPathMaps)' != 'true'{condition}">
           <MSBuild Projects="@(AnnotatedProjects->'%(FullPath)')"
                    Targets="$(_msCoverageSourceRootTargetName)"
                    Properties="TargetFramework=%(AnnotatedProjects.NearestTargetFramework)"
                    {parallel}
                    SkipNonexistentTargets="true">
             <Output TaskParameter="TargetOutputs" ItemName="_msCoverageLocalTopLevelSourceRoot" />
           </MSBuild>
           <ItemGroup>
             <_msCoverageByProject Include="@(_msCoverageLocalTopLevelSourceRoot->'%(MSBuildSourceProjectFile)')" OriginalPath="%(Identity)" />
             <_msCoverageMapping Include="@(_msCoverageByProject->'%(Identity)|%(OriginalPath)=%(MappedPath)')" />
           </ItemGroup>
           <PropertyGroup>
             <_msCoverageSourceRootMappingFilePath>$([MSBuild]::EnsureTrailingSlash('$(OutputPath)')).msCoverageSourceRootsMapping_$(AssemblyName)</_msCoverageSourceRootMappingFilePath>
           </PropertyGroup>
           <WriteLinesToFile File="$(_msCoverageSourceRootMappingFilePath)" Lines="@(_msCoverageMapping)" Overwrite="true"
                             Encoding="Unicode" Condition="'@(_msCoverageMapping)'!=''" WriteOnlyWhenDifferent="true" />
           <ItemGroup>
             <FileWrites Include="$(_msCoverageSourceRootMappingFilePath)" Condition="'@(_msCoverageMapping)'!=''" />
           </ItemGroup>
         </Target>
         """;
}
