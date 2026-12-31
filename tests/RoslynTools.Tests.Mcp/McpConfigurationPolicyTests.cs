using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.DependencyInjection;
using RoslynTools.Configuration;
using RoslynTools.Core.CommandDescriptors;
using RoslynTools.Daemon.Rpc;
using RoslynTools.Mcp;
using RoslynTools.Mcp.Tools;
using Shouldly;

namespace RoslynTools.Tests.Mcp;

public sealed class McpConfigurationPolicyTests
{
    [Fact]
    public async Task excluded_tools_are_absent_from_discovery_and_rejected_by_dispatch()
    {
        using var fixture = ConfigurationFixture.Create(
            """
            {
              "schemaVersion": 1,
              "mcp": { "enabledTools": ["outline"], "disabledTools": ["source"] }
            }
            """);
        var options = new McpHostOptions(configuration: fixture.Resolution);
        using var provider = McpTestHost.CreateProvider(options);
        var registry = provider.GetRequiredService<ToolRegistry>();

        registry.GetTools().Select(tool => tool.name).ShouldBe(["outline"]);

        var rejected = await registry.InvokeAsync(
            "source",
            JsonSerializer.SerializeToElement(new { symbol = "Example" }));
        rejected.isError.ShouldBeTrue();
        rejected.content.ShouldBe("Unknown tool: source");
    }

    [Fact]
    public async Task handshake_instructions_name_only_the_tools_a_narrowed_policy_leaves()
    {
        using var fixture = ConfigurationFixture.Create(
            """{"schemaVersion":1,"mcp":{"enabledTools":["prime","outline"]}}""");
        var options = new McpHostOptions(configuration: fixture.Resolution);

        var output = await McpProtocolHarness.RunAsync(
            """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18","capabilities":{},"clientInfo":{"name":"rt-policy-test","version":"1.0"}}}""",
            options);

        using var response = JsonDocument.Parse(
            output.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries)[0]);
        var instructions = response.RootElement.GetProperty("result")
            .GetProperty("instructions").GetString();
        instructions.ShouldNotBeNull();
        Regex.Matches(instructions, "`([a-z][a-z_]*)`")
            .Select(match => match.Groups[1].Value)
            .Where(name => name != "solution")
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ShouldBe(["outline", "prime"]);
        // The rules that name no tool still hold, so they stay.
        instructions.ShouldContain("`solution`");
        instructions.ShouldContain("preview");
    }

    [Theory]
    [InlineData("""{"enabledTools":["prime","outline"]}""", "outline")]
    [InlineData(
        """{"disabledTools":["suggest_command","search_symbols"]}""",
        "describe,outline,relationships,source")]
    public async Task prime_names_only_the_tools_a_narrowed_policy_leaves(string policy, string expected)
    {
        using var fixture = ConfigurationFixture.Create(
            $$"""{"schemaVersion":1,"mcp":{{policy}}}""");
        var options = new McpHostOptions(configuration: fixture.Resolution);
        using var provider = McpTestHost.CreateProvider(options);

        var result = await provider.GetRequiredService<ToolRegistry>()
            .InvokeAsync("prime", JsonSerializer.SerializeToElement(new { }));

        result.isError.ShouldBeFalse(result.content);
        using var payload = JsonDocument.Parse(result.content);
        payload.RootElement.GetProperty("mcpTools").EnumerateArray()
            .Select(tool => tool.GetString())
            .ShouldBe(expected.Split(','));
        result.structuredContent!.Value.GetProperty("mcpTools").EnumerateArray()
            .Select(tool => tool.GetString())
            .ShouldBe(expected.Split(','));
    }

    [Fact]
    public void unknown_exact_tool_name_is_a_file_specific_startup_error()
    {
        using var fixture = ConfigurationFixture.Create(
            """
            {
              "schemaVersion": 1,
              "mcp": { "enabledTools": ["missing_tool"] }
            }
            """);
        var options = new McpHostOptions(configuration: fixture.Resolution);
        using var provider = McpTestHost.CreateProvider(options);
        var descriptors = provider.GetRequiredService<ApplicationCommandCatalog>();

        var validated = McpConfigurationValidator.Validate(fixture.Resolution, descriptors);

        validated.IsValid.ShouldBeFalse();
        validated.RepositoryFile.IsValid.ShouldBeFalse();
        validated.Diagnostics.ShouldContain(diagnostic =>
            diagnostic.Path == fixture.ConfigurationPath
            && diagnostic.Message.Contains("missing_tool", StringComparison.Ordinal));
    }

    [Fact]
    public void repository_policy_cannot_grant_trust_for_a_write_tool()
    {
        using var fixture = ConfigurationFixture.Create(
            """{"schemaVersion":1,"mcp":{"enabledTools":["move_slice"]}}""");
        using var untrusted = McpTestHost.CreateProvider(
            new McpHostOptions(configuration: fixture.Resolution));
        using var trusted = McpTestHost.CreateProvider(
            new McpHostOptions(fixture.Repository, configuration: fixture.Resolution));

        untrusted.GetRequiredService<ToolRegistry>().GetTools().ShouldBeEmpty();
        trusted.GetRequiredService<ToolRegistry>().GetTools()
            .Select(tool => tool.name).ShouldBe(["move_slice"]);
    }

    [Fact]
    public void mcp_policy_does_not_remove_the_corresponding_cli_command()
    {
        using var fixture = ConfigurationFixture.Create(
            """{"schemaVersion":1,"mcp":{"disabledTools":["outline"]}}""");
        using var provider = McpTestHost.CreateProvider(
            new McpHostOptions(configuration: fixture.Resolution));

        provider.GetRequiredService<ToolRegistry>().GetTools()
            .Select(tool => tool.name).ShouldNotContain("outline");
        global::RoslynTools.App.Commands.Select(command => command.Info.Name)
            .ShouldContain("outline");
    }

    [Fact]
    public void configuration_inspection_remains_local_to_the_cli_host()
    {
        using var fixture = ConfigurationFixture.Create("""{"schemaVersion":1}""");
        using var provider = McpTestHost.CreateProvider(
            new McpHostOptions(configuration: fixture.Resolution));

        global::RoslynTools.App.LocalOnlyCommandNames.ShouldContain("config");
        global::RoslynTools.App.Commands.Select(command => command.Info.Name)
            .ShouldContain("config");
        provider.GetRequiredService<ApplicationCommandCatalog>().All
            .ShouldNotContain(descriptor => descriptor.ToolName == "config");
    }

    [Fact]
    public async Task mcp_process_rejects_an_unknown_configured_tool_before_protocol_input()
    {
        using var fixture = ConfigurationFixture.Create(
            """{"schemaVersion":1,"mcp":{"enabledTools":["missing_tool"]}}""");

        var result = await RunMcpAsync(fixture, input: null);

        result.ExitCode.ShouldBe(2);
        result.Stdout.ShouldBeEmpty();
        result.Stderr.ShouldContain("missing_tool");
        result.Stderr.ShouldContain(fixture.ConfigurationPath);
    }

    [Fact]
    public async Task mcp_process_applies_repository_policy_to_tools_list()
    {
        using var fixture = ConfigurationFixture.Create(
            """{"schemaVersion":1,"mcp":{"enabledTools":["outline"]}}""");

        var result = await RunMcpAsync(
            fixture,
            """{"jsonrpc":"2.0","method":"tools/list","id":1}""");

        result.ExitCode.ShouldBe(0, result.Stderr);
        using var document = JsonDocument.Parse(result.Stdout);
        document.RootElement.GetProperty("result").GetProperty("tools")
            .EnumerateArray().Select(tool => tool.GetProperty("name").GetString())
            .ShouldBe(["outline"]);
    }

    [Fact]
    public async Task mcp_process_applies_the_configured_daemon_setting_before_the_first_call()
    {
        // Auto-start is off, so an enabled daemon is unavailable and no daemon process begins.
        using var fixture = ConfigurationFixture.Create(
            """{"schemaVersion":1,"daemon":{"enabled":true,"autoStart":false}}""");

        var solution = Path.Combine(fixture.Repository, "App.slnx");
        await File.WriteAllTextAsync(solution, "<Solution />");

        var result = await RunMcpAsync(
            fixture,
            JsonSerializer.Serialize(new
            {
                jsonrpc = "2.0",
                method = "tools/call",
                id = 1,
                @params = new
                {
                    name = "search_symbols",
                    arguments = new { solution, query = "Widget" }
                }
            }),
            "--trust-repository",
            fixture.Repository);

        result.ExitCode.ShouldBe(0, result.Stderr);
        result.Stdout.ShouldContain("rt maintainer daemon start");
    }

    private static async Task<ProcessResult> RunMcpAsync(
        ConfigurationFixture fixture,
        string? input,
        params string[] hostArguments)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = "dotnet",
            WorkingDirectory = fixture.Repository,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        startInfo.ArgumentList.Add(FindMcpDll());
        foreach (var argument in hostArguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        startInfo.Environment["HOME"] = fixture.Home;
        startInfo.Environment["USERPROFILE"] = fixture.Home;
        startInfo.Environment["XDG_DATA_HOME"] = Path.Combine(fixture.Home, ".local", "share");
        startInfo.Environment["LOCALAPPDATA"] = Path.Combine(fixture.Home, ".local", "share");
        // The repository's own setting decides, in a state folder no real daemon uses.
        startInfo.Environment.Remove(HostConfigurationEnvironment.DaemonEnabled);
        startInfo.Environment.Remove(HostConfigurationEnvironment.DaemonAutoStart);
        startInfo.Environment[DaemonStatePaths.StateDirectoryEnvironmentVariable] =
            Path.Combine(fixture.Home, ".rt");
        using var process = Process.Start(startInfo)
                            ?? throw new InvalidOperationException("Failed to start the MCP host.");
        var response = string.Empty;
        if (input is not null)
        {
            await process.StandardInput.WriteLineAsync(
                """{"jsonrpc":"2.0","method":"initialize","id":-1,"params":{"protocolVersion":"2024-11-05","capabilities":{},"clientInfo":{"name":"rt-tests","version":"1.0"}}}""");
            await process.StandardInput.FlushAsync();
            var initialization = await process.StandardOutput.ReadLineAsync()
                .WaitAsync(TimeSpan.FromSeconds(10));
            initialization.ShouldNotBeNullOrWhiteSpace();
            using (var document = JsonDocument.Parse(initialization))
                document.RootElement.GetProperty("id").GetInt32().ShouldBe(-1);
            await process.StandardInput.WriteLineAsync(
                """{"jsonrpc":"2.0","method":"notifications/initialized"}""");
            await process.StandardInput.WriteLineAsync(input);
            await process.StandardInput.FlushAsync();
            response = await process.StandardOutput.ReadLineAsync()
                .WaitAsync(TimeSpan.FromSeconds(10))
                ?? throw new EndOfStreamException("The MCP host did not answer tools/list.");
        }
        process.StandardInput.Close();
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
        return new ProcessResult(process.ExitCode, response + await stdout, await stderr);
    }

    // The host beside this test is the one just built, whichever output folder the build used.
    private static string FindMcpDll() => Path.Combine(AppContext.BaseDirectory, "RoslynTools.Mcp.dll");

    private sealed record ProcessResult(int ExitCode, string Stdout, string Stderr);

    private sealed class ConfigurationFixture : IDisposable
    {
        private ConfigurationFixture(
            string root,
            string configurationPath,
            HostConfigurationResolution resolution)
        {
            Root = root;
            Home = Path.Combine(root, "home");
            Repository = Path.Combine(root, "repo");
            ConfigurationPath = configurationPath;
            Resolution = resolution;
        }

        private string Root { get; }
        internal string Home { get; }
        internal string Repository { get; }
        internal string ConfigurationPath { get; }
        internal HostConfigurationResolution Resolution { get; }

        internal static ConfigurationFixture Create(string json)
        {
            var root = Path.Combine(Path.GetTempPath(), $"rt-mcp-config-{Guid.NewGuid():N}");
            var home = Path.Combine(root, "home");
            var repository = Path.Combine(root, "repo");
            var marker = Path.Combine(repository, ".git");
            var config = Path.Combine(repository, ".rt", "config.json");
            Directory.CreateDirectory(marker);
            Directory.CreateDirectory(Path.GetDirectoryName(config)!);
            Directory.CreateDirectory(home);
            File.WriteAllText(config, json);
            var loader = new HostConfigurationLoader(
                _ => null,
                candidate => string.Equals(candidate, marker, StringComparison.Ordinal));
            return new ConfigurationFixture(root, config, loader.Resolve(repository, home));
        }

        public void Dispose()
        {
            if (Directory.Exists(Root))
                TestDirectories.DeleteRecursive(Root);
        }
    }
}
