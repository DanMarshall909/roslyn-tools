using RoslynTools.Daemon.Rpc;
using RoslynTools.Tests.Infrastructure;
using Shouldly;

namespace RoslynTools.Tests.Daemon;

/// <summary>Starts real rt processes side by side and counts the engines they create.</summary>
public sealed class SingleEngineProcessTests
{
    private const int ParallelClients = 4;
    // Long enough for a slow machine, short enough that a failed test leaves nothing behind.
    private const string IdleTimeoutSeconds = "120";
    private const string DaemonStarted = "daemon starting PID";
    private static readonly TimeSpan JourneyTimeout = TimeSpan.FromMinutes(5);

    [Fact]
    public async Task Parallel_clients_share_one_daemon_and_a_refactoring_takes_its_place()
    {
        var root = Directory.CreateTempSubdirectory("rt-single-engine-").FullName;
        var state = Path.Combine(root, "state");
        var repository = CreateRepository(root);
        var solution = Path.Combine(repository, "App.slnx");
        var environment = new Dictionary<string, string?>
        {
            [DaemonRuntime.ExperimentEnvironmentVariable] = "1",
            [DaemonStatePaths.StateDirectoryEnvironmentVariable] = state,
            [DaemonLaunchOptions.IdleTimeoutEnvironmentVariable] = IdleTimeoutSeconds
        };

        try
        {
            await SearchInParallelAsync();
            CountDaemonStarts().ShouldBe(1);
            await SearchInParallelAsync();
            CountDaemonStarts().ShouldBe(1, "a second wave must reuse the running daemon");

            var preview = await RunAsync(
                $"refactor make-sealed --type Widget --solution \"{solution}\" --trust-repository --dry-run");
            preview.ExitCode.ShouldBe(0, preview.Stderr);
            ExclusiveFileLease.IsHeld(Path.Combine(state, Path.GetFileName(DaemonStatePaths.EngineLockFile)))
                .ShouldBeFalse("the refactoring stops the daemon and frees the engine when it exits");

            await SearchInParallelAsync();
            CountDaemonStarts().ShouldBe(2);
        }
        finally
        {
            await RunAsync("maintainer daemon stop");
            TestDirectories.DeleteRecursive(root);
        }

        async Task SearchInParallelAsync()
        {
            var results = await Task.WhenAll(Enumerable.Range(0, ParallelClients).Select(_ => RunAsync(
                $"inspect search-symbols Widget --solution \"{solution}\" --trust-repository")));
            foreach (var result in results)
            {
                result.ExitCode.ShouldBe(0, result.Stderr);
                result.Stdout.ShouldContain("Widget");
            }
        }

        int CountDaemonStarts()
        {
            using var log = new StreamReader(new FileStream(
                Path.Combine(state, "daemon.log"), FileMode.Open, FileAccess.Read, FileShare.ReadWrite));
            return log.ReadToEnd().Split(DaemonStarted).Length - 1;
        }

        Task<CommandResult> RunAsync(string arguments) =>
            RtCliHost.RunAsync(arguments, repository, environment).WaitAsync(JourneyTimeout);
    }

    internal static string CreateRepository(string root)
    {
        var repository = Path.Combine(root, "repository");
        Directory.CreateDirectory(Path.Combine(repository, ".git"));
        var project = Path.Combine(repository, "App");
        Directory.CreateDirectory(project);
        File.WriteAllText(
            Path.Combine(repository, "App.slnx"),
            """<Solution><Project Path="App/App.csproj" /></Solution>""");
        File.WriteAllText(
            Path.Combine(project, "App.csproj"),
            """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
            </Project>
            """);
        File.WriteAllText(Path.Combine(project, "Widget.cs"), "namespace App;\n\npublic class Widget;\n");
        return repository;
    }
}
