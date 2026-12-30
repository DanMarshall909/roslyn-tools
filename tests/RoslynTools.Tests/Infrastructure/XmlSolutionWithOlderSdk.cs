using System.Diagnostics;
using RoslynTools.Daemon.Rpc;
using Shouldly;

namespace RoslynTools.Tests.Infrastructure;

/// <summary>
///     The MSBuild of a .NET 8 SDK cannot read a .slnx file. MSBuild is chosen once in each process,
///     so these cases start a real rt in a repository that selects that SDK.
/// </summary>
public sealed class XmlSolutionWithOlderSdk
{
    private const int SdkMajorVersion = 8;
    private const string PlainProject = "<Project Path=\"App/App.csproj\" />";
    private const string NotRead = "the solution could not be read";
    private const string MapsConfiguration = "it builds a project with another configuration or platform";
    private static readonly string[] MsBuildVariables = ["MSBUILD_EXE_PATH", "MSBuildExtensionsPath", "MSBuildSDKsPath"];
    private static readonly TimeSpan JourneyTimeout = TimeSpan.FromMinutes(5);

    [SkippableTheory]
    [InlineData(PlainProject, null)]
    [InlineData("<Project Path=\"App/App.csproj\"><BuildType Project=\"Release\" /></Project>", MapsConfiguration)]
    public async Task an_xml_solution_is_judged_on_its_content(string content, string? reason)
    {
        var sdk = FindSdk();
        Skip.If(sdk is null, $"Requires an installed .NET {SdkMajorVersion} SDK.");
        using var files = new WorkspaceLoaderTestProject();
        var repository = Directory.CreateDirectory(Path.Combine(files.RootDir, "repository")).FullName;
        Directory.CreateDirectory(Path.Combine(repository, "App"));
        await WriteAsync("global.json", $$"""{ "sdk": { "version": "{{sdk}}", "rollForward": "disable" } }""");
        await WriteAsync(".gitignore", "bin/\nobj/\n");
        await WriteAsync("S.slnx", $"<Solution>{content}</Solution>");
        await WriteAsync("App/App.csproj",
            $"<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net{SdkMajorVersion}.0</TargetFramework></PropertyGroup></Project>");
        await WriteAsync("App/Widget.cs", "namespace App;\n\npublic class Widget;\n");
        await RunAsync("git", "init --quiet");
        await RunAsync("dotnet", "restore App/App.csproj");

        var result = await RtCliHost.RunAsync(
            $"find-unused --solution \"{Path.Combine(repository, "S.slnx")}\" --trust-repository --json --full-workspace-evidence",
            repository,
            new Dictionary<string, string?>
            {
                [DaemonRuntime.ExperimentEnvironmentVariable] = "0",
                [DaemonStatePaths.StateDirectoryEnvironmentVariable] = Path.Combine(files.RootDir, "state")
            }).WaitAsync(JourneyTimeout);

        var reported = result.Stdout + result.Stderr;
        reported.ShouldContain($"\"sdkIdentity\": \"{sdk}@");
        if (reason is null)
        {
            result.ExitCode.ShouldBe(0, reported);
            reported.ShouldNotContain(NotRead);
            reported.ShouldContain("\"state\": \"Complete\"");
        }
        else
        {
            reported.ShouldNotContain("\"state\": \"Complete\"");
            reported.ShouldContain(reason);
        }

        Task WriteAsync(string name, string text) => File.WriteAllTextAsync(Path.Combine(repository, name), text);

        async Task RunAsync(string program, string arguments)
        {
            var start = new ProcessStartInfo(program, arguments)
            {
                WorkingDirectory = repository,
                UseShellExecute = false,
                RedirectStandardOutput = true
            };
            // This process already chose an SDK, and its variables would override the one in global.json.
            foreach (var name in MsBuildVariables)
                start.Environment.Remove(name);
            using var process = Process.Start(start).ShouldNotBeNull();
            var output = await process.StandardOutput.ReadToEndAsync().WaitAsync(JourneyTimeout);
            await process.WaitForExitAsync().WaitAsync(JourneyTimeout);
            process.ExitCode.ShouldBe(0, output);
        }
    }

    private static string? FindSdk() => Directory
        .EnumerateDirectories(Path.GetDirectoryName(MsBuildSdkPath()).ShouldNotBeNull(), $"{SdkMajorVersion}.*")
        .Where(path => File.Exists(Path.Combine(path, "MSBuild.dll")))
        .Select(Path.GetFileName)
        .Order(StringComparer.Ordinal)
        .LastOrDefault();

    private static string MsBuildSdkPath() =>
        Path.GetDirectoryName(typeof(Microsoft.Build.Evaluation.Project).Assembly.Location).ShouldNotBeNull();
}
