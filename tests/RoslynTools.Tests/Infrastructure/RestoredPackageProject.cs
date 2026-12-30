using System.Text.Json;
using System.Text.Json.Nodes;
using RoslynTools.Core;
using Shouldly;

namespace RoslynTools.Tests.Infrastructure;

/// <summary>
///     A one-project solution with one hand-written restored package. Nothing is downloaded, and the
///     SDK is whichever one the test process registered, so results do not depend on the machine.
///     Without build files in the package, nothing prevents reuse of the loaded workspace.
/// </summary>
internal sealed class RestoredPackageProject : IDisposable
{
    internal const string TargetFramework = "net10.0";
    internal const string InertProps =
        "<Project><PropertyGroup><SampleBuildEnabled>true</SampleBuildEnabled></PropertyGroup></Project>";
    internal const string InertTargets =
        "<Project><PropertyGroup><SampleBuildLoaded>true</SampleBuildLoaded></PropertyGroup></Project>";

    private const string PackageId = "Sample.Build";
    private const string PackageVersion = "1.0.0";
    private const string ProjectName = "App";

    private readonly WorkspaceLoaderTestProject _files = new();
    private readonly WorkspaceLoaderTestProject _packages = new();

    private RestoredPackageProject()
    {
        SolutionPath = _files.AddSolution("", "Packaged", ProjectName).SolutionPath;
    }

    internal string SolutionPath { get; }

    internal string RootDir => _files.RootDir;

    internal string ProjectDirectory => Path.Combine(RootDir, ProjectName);

    internal string ProjectPath => Path.Combine(ProjectDirectory, $"{ProjectName}.csproj");

    internal string CentralVersionsPath => Path.Combine(RootDir, "Directory.Packages.props");

    internal string GeneratedPropsPath => Path.Combine(ProjectDirectory, "obj", $"{ProjectName}.csproj.nuget.g.props");

    internal string PackageDirectory =>
        Path.Combine(_packages.RootDir, PackageId.ToLowerInvariant(), PackageVersion);

    internal string PropsPath => Path.Combine(PackageDirectory, "build", $"{PackageId}.props");

    internal string TargetsPath => Path.Combine(PackageDirectory, "build", $"{PackageId}.targets");

    internal string OuterTargetsPath =>
        Path.Combine(PackageDirectory, "buildMultiTargeting", $"{PackageId}.targets");

    internal static async Task<RestoredPackageProject> CreateAsync(
        string props = InertProps,
        string targets = InertTargets,
        bool declarePackage = true,
        string? outerTargets = null,
        string projectXml = "",
        bool centralVersions = false,
        bool hasBuildFiles = true)
    {
        var project = new RestoredPackageProject();
        await project.WriteAsync(
            props, targets, declarePackage, outerTargets, projectXml, centralVersions, hasBuildFiles);
        return project;
    }

    internal async Task<WorkspaceLoadResult> LoadAsync()
    {
        using var trust = RepositoryTrustContext.UseExplicitTrust(RootDir);
        using var loader = new WorkspaceLoader();
        return await loader.LoadWorkspaceResultAsync(SolutionPath, CancellationToken.None);
    }

    /// <summary>Adds a message that the restore recorded. The SDK reports it again in every build.</summary>
    internal async Task AddRestoreMessageAsync(string code, string message, string level = "Warning")
    {
        var path = Path.Combine(ProjectDirectory, "obj", "project.assets.json");
        var assets = JsonNode.Parse(await File.ReadAllTextAsync(path)).ShouldNotBeNull().AsObject();
        if (assets["logs"] is not JsonArray logs)
            assets["logs"] = logs = [];
        logs.Add(new JsonObject
        {
            ["code"] = code,
            ["level"] = level,
            ["warningLevel"] = 1,
            ["message"] = message,
            ["libraryId"] = PackageId,
            ["targetGraphs"] = new JsonArray(TargetFramework)
        });
        await File.WriteAllTextAsync(path, assets.ToJsonString());
    }

    public void Dispose()
    {
        _files.Dispose();
        _packages.Dispose();
    }

    private async Task WriteAsync(
        string props,
        string targets,
        bool declarePackage,
        string? outerTargets,
        string projectXml,
        bool centralVersions,
        bool hasBuildFiles)
    {
        if (hasBuildFiles)
        {
            await WriteFileAsync(PropsPath, props);
            await WriteFileAsync(TargetsPath, targets);
        }
        else
        {
            Directory.CreateDirectory(PackageDirectory);
        }

        if (outerTargets is not null)
            await WriteFileAsync(OuterTargetsPath, outerTargets);

        var frameworks = outerTargets is null
            ? $"<TargetFramework>{TargetFramework}</TargetFramework>"
            : $"<TargetFrameworks>{TargetFramework}</TargetFrameworks>";
        var version = centralVersions ? "" : $"Version=\"{PackageVersion}\" ";
        var reference = declarePackage
            ? $"<ItemGroup><PackageReference Include=\"{PackageId}\" {version}/></ItemGroup>"
            : "";
        if (centralVersions)
            await WriteFileAsync(CentralVersionsPath,
                "<Project><PropertyGroup><ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally></PropertyGroup>"
                + $"<ItemGroup><PackageVersion Include=\"{PackageId}\" Version=\"{PackageVersion}\" /></ItemGroup></Project>");
        await WriteFileAsync(ProjectPath,
            $"<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup>{frameworks}</PropertyGroup>{reference}{projectXml}</Project>");
        var sdkPath = Path.TrimEndingDirectorySeparator(
            global::RoslynTools.MsBuildBootstrap.GetRegisteredSdkInstance().ShouldNotBeNull().MSBuildPath);
        await WriteFileAsync(Path.Combine(RootDir, "global.json"), JsonSerializer.Serialize(new
        {
            sdk = new { version = Path.GetFileName(sdkPath), rollForward = "disable" }
        }));

        var obj = Path.Combine(ProjectDirectory, "obj");
        await WriteFileAsync(Path.Combine(obj, "project.assets.json"),
            AssetsJson(outerTargets is not null, declarePackage, centralVersions, hasBuildFiles));

        // NuGet writes the package root as $(UserProfile)... for a package folder in the user's
        // profile. This is the same kind of path: only an MSBuild evaluation can resolve it.
        // NuGet tests the target framework only in a project that can have several.
        var innerCondition = outerTargets is null ? "" : $"'$(TargetFramework)' == '{TargetFramework}' AND ";
        var root = (hasBuildFiles
                       ? "$(MSBuildThisFileDirectory)" + Path.GetRelativePath(obj, _packages.RootDir)
                       : _packages.RootDir)
                   + Path.DirectorySeparatorChar;
        await WriteFileAsync(Path.Combine(obj, $"{ProjectName}.csproj.nuget.g.props"),
            $"""
             <Project ToolsVersion="14.0" xmlns="http://schemas.microsoft.com/developer/msbuild/2003">
               <PropertyGroup Condition=" '$(ExcludeRestorePackageImports)' != 'true' ">
                 <RestoreSuccess Condition=" '$(RestoreSuccess)' == '' ">True</RestoreSuccess>
                 <RestoreTool Condition=" '$(RestoreTool)' == '' ">NuGet</RestoreTool>
                 <ProjectAssetsFile Condition=" '$(ProjectAssetsFile)' == '' ">$(MSBuildThisFileDirectory)project.assets.json</ProjectAssetsFile>
                 <NuGetPackageRoot Condition=" '$(NuGetPackageRoot)' == '' ">{root}</NuGetPackageRoot>
                 <NuGetPackageFolders Condition=" '$(NuGetPackageFolders)' == '' ">{root}</NuGetPackageFolders>
                 <NuGetProjectStyle Condition=" '$(NuGetProjectStyle)' == '' ">PackageReference</NuGetProjectStyle>
                 <NuGetToolVersion Condition=" '$(NuGetToolVersion)' == '' ">6.0.0</NuGetToolVersion>
               </PropertyGroup>
               {(hasBuildFiles ? ImportGroup("build", "props", innerCondition) : "")}
             </Project>
             """);
        var outerImports = outerTargets is null
            ? ""
            : ImportGroup("buildMultiTargeting", "targets", "'$(TargetFramework)' == '' AND ");
        await WriteFileAsync(Path.Combine(obj, $"{ProjectName}.csproj.nuget.g.targets"),
            $"""
             <Project ToolsVersion="14.0" xmlns="http://schemas.microsoft.com/developer/msbuild/2003">
               {(hasBuildFiles ? ImportGroup("build", "targets", innerCondition) : "")}
               {outerImports}
             </Project>
             """);
    }

    private static string ImportGroup(string folder, string extension, string frameworkCondition)
    {
        var path = $"$(NuGetPackageRoot){PackageId.ToLowerInvariant()}/{PackageVersion}/{folder}/{PackageId}.{extension}";
        return $"<ImportGroup Condition=\" {frameworkCondition}'$(ExcludeRestorePackageImports)' != 'true' \">"
               + $"<Import Project=\"{path}\" Condition=\"Exists('{path}')\" /></ImportGroup>";
    }

    private string AssetsJson(bool hasOuterTargets, bool declarePackage, bool centralVersions, bool hasBuildFiles)
    {
        string[] innerFiles = hasBuildFiles ? [$"build/{PackageId}.props", $"build/{PackageId}.targets"] : [];
        string[] outerFiles = hasOuterTargets ? [$"buildMultiTargeting/{PackageId}.targets"] : [];
        var identity = $"{PackageId}/{PackageVersion}";
        var packageFolder = _packages.RootDir + Path.DirectorySeparatorChar;
        return JsonSerializer.Serialize(new
        {
            version = 3,
            targets = new Dictionary<string, object>
            {
                [TargetFramework] = new Dictionary<string, object>
                {
                    [identity] = new
                    {
                        type = "package",
                        build = innerFiles.ToDictionary(file => file, _ => new { }),
                        buildMultiTargeting = outerFiles.ToDictionary(file => file, _ => new { })
                    }
                }
            },
            libraries = new Dictionary<string, object>
            {
                [identity] = new
                {
                    sha512 = "",
                    type = "package",
                    path = $"{PackageId.ToLowerInvariant()}/{PackageVersion}",
                    files = innerFiles.Concat(outerFiles)
                }
            },
            projectFileDependencyGroups = new Dictionary<string, object>
            {
                [TargetFramework] = new[] { $"{PackageId} >= {PackageVersion}" }
            },
            packageFolders = new Dictionary<string, object> { [packageFolder] = new { } },
            project = new
            {
                version = PackageVersion,
                restore = new
                {
                    projectUniqueName = ProjectPath,
                    projectName = ProjectName,
                    projectPath = ProjectPath,
                    packagesPath = packageFolder,
                    outputPath = Path.Combine(ProjectDirectory, "obj") + Path.DirectorySeparatorChar,
                    projectStyle = "PackageReference",
                    originalTargetFrameworks = new[] { TargetFramework }
                },
                frameworks = new Dictionary<string, object>
                {
                    [TargetFramework] = new
                    {
                        targetAlias = TargetFramework,
                        dependencies = Packages(declarePackage, new { target = "Package", version = $"[{PackageVersion}, )" }),
                        centralPackageVersions = Packages(centralVersions, PackageVersion),
                        frameworkReferences = new Dictionary<string, object>
                        {
                            ["Microsoft.NETCore.App"] = new { privateAssets = "all" }
                        }
                    }
                }
            }
        });
    }

    private static Dictionary<string, object> Packages(bool present, object value) =>
        present ? new Dictionary<string, object> { [PackageId] = value } : [];

    private static async Task WriteFileAsync(string path, string contents)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllTextAsync(path, contents);
    }
}
