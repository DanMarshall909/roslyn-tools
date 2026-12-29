using RoslynTools.Daemon.Rpc;
using RoslynTools.Configuration;
using Shouldly;

namespace RoslynTools.Tests.Mcp.Daemon;

public sealed class McpDaemonLauncherTests
{
    [Fact]
    public void Default_idle_timeout_is_ten_minutes()
    {
        DaemonLaunchOptions.FromEnvironment(_ => null).IdleTimeout
            .ShouldBe(TimeSpan.FromMinutes(10));
    }

    [Fact]
    public void Idle_timeout_can_be_configured_for_installations()
    {
        DaemonLaunchOptions.FromEnvironment(
                name => name == DaemonLaunchOptions.IdleTimeoutEnvironmentVariable ? "45" : null)
            .IdleTimeout.ShouldBe(TimeSpan.FromSeconds(45));
    }

    [Fact]
    public void Effective_configuration_controls_lazy_daemon_lifetime()
    {
        var configuration = new EffectiveDaemonConfiguration(
            Enabled: true,
            EnabledSource: "repository",
            AutoStart: true,
            AutoStartSource: "repository",
            IdleTimeout: TimeSpan.FromSeconds(75),
            IdleTimeoutSource: "repository");

        DaemonLaunchOptions.FromConfiguration(configuration).IdleTimeout
            .ShouldBe(TimeSpan.FromSeconds(75));
    }

    [Fact]
    public void Published_mcp_host_launches_the_sibling_rt_apphost()
    {
        using var directory = new TemporaryDirectory();
        var executable = Path.Combine(directory.Path, "rt");
        File.WriteAllText(executable, string.Empty);

        var command = DaemonLauncher.ResolveLaunchCommand(
            [directory.Path],
            isWindows: false,
            TimeSpan.FromMinutes(10));

        command.FileName.ShouldBe(executable);
        command.Arguments.ShouldBe([
            "--daemon-serve",
            "--idle-timeout-seconds",
            "600"
        ]);
    }

    [Fact]
    public void Source_build_falls_back_to_dotnet_and_the_sibling_rt_dll()
    {
        using var directory = new TemporaryDirectory();
        var assembly = Path.Combine(directory.Path, "rt.dll");
        File.WriteAllText(assembly, string.Empty);
        WriteRuntimeConfiguration(directory.Path, """{"runtimeOptions":{"framework":{}}}""");

        var command = DaemonLauncher.ResolveLaunchCommand(
            [directory.Path],
            isWindows: false,
            TimeSpan.FromSeconds(5));

        command.FileName.ShouldBe("dotnet");
        command.Arguments.ShouldBe([
            assembly,
            "--daemon-serve",
            "--idle-timeout-seconds",
            "5"
        ]);
    }

    [Fact]
    public void Released_host_finds_rt_where_it_was_installed_and_not_where_it_unpacked_itself()
    {
        using var installed = new TemporaryDirectory();
        using var unpacked = new TemporaryDirectory();
        var executable = Path.Combine(installed.Path, "rt.exe");
        File.WriteAllText(executable, string.Empty);
        File.WriteAllText(Path.Combine(unpacked.Path, "rt.dll"), string.Empty);

        var command = DaemonLauncher.ResolveLaunchCommand(
            [installed.Path, unpacked.Path], isWindows: true, TimeSpan.FromSeconds(5));

        command.FileName.ShouldBe(executable);
        command.Directory.ShouldBe(installed.Path);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("""{"runtimeOptions":{"includedFrameworks":[]}}""")]
    public void A_self_contained_rt_dll_is_never_run_with_dotnet(string? runtimeConfiguration)
    {
        using var unpacked = new TemporaryDirectory();
        File.WriteAllText(Path.Combine(unpacked.Path, "rt.dll"), string.Empty);
        if (runtimeConfiguration is not null)
        {
            WriteRuntimeConfiguration(unpacked.Path, runtimeConfiguration);
        }

        Should.Throw<DaemonExecutableMissingException>(() => DaemonLauncher.ResolveLaunchCommand(
                [unpacked.Path], isWindows: true, TimeSpan.FromSeconds(5)))
            .Message.ShouldContain(unpacked.Path);
    }

    [Fact]
    public void A_build_is_known_by_its_contents_wherever_it_is_installed()
    {
        using var first = new TemporaryDirectory();
        using var second = new TemporaryDirectory();
        DaemonBuild.Identify(first.Path).ShouldBeNull();
        File.WriteAllText(Path.Combine(first.Path, "RoslynTools.dll"), "one");
        File.WriteAllText(Path.Combine(second.Path, "RoslynTools.dll"), "one");
        var original = DaemonBuild.Identify(first.Path).ShouldNotBeNull();
        DaemonBuild.Identify(second.Path).ShouldBe(original);

        File.WriteAllText(Path.Combine(first.Path, "RoslynTools.dll"), "changed");

        DaemonBuild.Identify(first.Path).ShouldNotBe(original);
    }

    private static void WriteRuntimeConfiguration(string directory, string content) =>
        File.WriteAllText(Path.Combine(directory, "rt.runtimeconfig.json"), content);

    private sealed class TemporaryDirectory : IDisposable
    {
        internal TemporaryDirectory()
        {
            Path = System.IO.Path.Combine(
                System.IO.Path.GetTempPath(),
                $"roslyn-tools-{Guid.NewGuid():N}");
            Directory.CreateDirectory(Path);
        }

        internal string Path { get; }

        public void Dispose()
        {
            TestDirectories.DeleteRecursive(Path);
        }
    }
}
