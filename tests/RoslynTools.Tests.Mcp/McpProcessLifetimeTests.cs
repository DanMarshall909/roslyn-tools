using System.Diagnostics;
using System.Text.Json;
using RoslynTools.Mcp;
using Shouldly;

namespace RoslynTools.Tests.Mcp;

public sealed class McpProcessLifetimeTests
{
    [Fact]
    public void options_default_to_a_ten_minute_idle_release_and_the_real_parent()
    {
        var options = McpProcessLifetimeOptions.FromEnvironment(_ => null, out var warnings);

        options.IdleWorkspaceRelease.ShouldBe(TimeSpan.FromMinutes(10));
        options.ParentProcessIdOverride.ShouldBeNull();
        warnings.ShouldBeEmpty();
    }

    [Fact]
    public void options_read_idle_release_seconds_and_a_parent_override()
    {
        var environment = new Dictionary<string, string>
        {
            [McpProcessLifetimeOptions.IdleReleaseEnvironmentVariable] = "90",
            [McpProcessLifetimeOptions.ParentProcessEnvironmentVariable] = "4242"
        };

        var options = McpProcessLifetimeOptions.FromEnvironment(
            name => environment.GetValueOrDefault(name),
            out var warnings);

        options.IdleWorkspaceRelease.ShouldBe(TimeSpan.FromSeconds(90));
        options.ParentProcessIdOverride.ShouldBe(4242);
        warnings.ShouldBeEmpty();
    }

    [Fact]
    public void zero_idle_release_seconds_disables_idle_release()
    {
        var options = McpProcessLifetimeOptions.FromEnvironment(
            name => name == McpProcessLifetimeOptions.IdleReleaseEnvironmentVariable ? "0" : null,
            out var warnings);

        options.IdleWorkspaceRelease.ShouldBeNull();
        warnings.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(McpProcessLifetimeOptions.IdleReleaseEnvironmentVariable, "ten")]
    [InlineData(McpProcessLifetimeOptions.IdleReleaseEnvironmentVariable, "-5")]
    [InlineData(McpProcessLifetimeOptions.ParentProcessEnvironmentVariable, "parent")]
    [InlineData(McpProcessLifetimeOptions.ParentProcessEnvironmentVariable, "0")]
    public void invalid_values_warn_and_keep_the_defaults(string name, string value)
    {
        var options = McpProcessLifetimeOptions.FromEnvironment(
            candidate => candidate == name ? value : null,
            out var warnings);

        options.IdleWorkspaceRelease.ShouldBe(TimeSpan.FromMinutes(10));
        options.ParentProcessIdOverride.ShouldBeNull();
        warnings.ShouldHaveSingleItem().ShouldContain(name);
    }

    [Fact]
    public void parent_process_id_resolves_for_a_spawned_child()
    {
        if (OperatingSystem.IsMacOS())
            return;

        using var child = StartIdleServer();
        try
        {
            ParentProcess.TryGetParentId(child.Id).ShouldBe(Environment.ProcessId);
        }
        finally
        {
            Stop(child);
        }
    }

    [Fact]
    public async Task server_exits_when_its_parent_exits_even_though_stdin_stays_open()
    {
        using var parent = StartIdleServer();
        using var server = StartIdleServer(new Dictionary<string, string>
        {
            [McpProcessLifetimeOptions.ParentProcessEnvironmentVariable] =
                parent.Id.ToString(System.Globalization.CultureInfo.InvariantCulture)
        });
        try
        {
            await InitializeAsync(server);

            Stop(parent);

            await server.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
            server.HasExited.ShouldBeTrue();
        }
        finally
        {
            Stop(parent);
            Stop(server);
        }
    }

    [Fact]
    public async Task server_still_exits_when_stdin_closes()
    {
        using var server = StartIdleServer();
        try
        {
            await InitializeAsync(server);

            server.StandardInput.Close();

            await server.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
            server.ExitCode.ShouldBe(0);
        }
        finally
        {
            Stop(server);
        }
    }

    private static async Task InitializeAsync(Process server)
    {
        await server.StandardInput.WriteLineAsync(JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0",
            id = 1,
            method = "initialize",
            @params = new
            {
                protocolVersion = "2025-06-18",
                capabilities = new { },
                clientInfo = new { name = "rt-lifetime-test", version = "1.0" }
            }
        }));
        await server.StandardInput.FlushAsync();
        var line = await server.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(30));
        line.ShouldNotBeNullOrWhiteSpace();
    }

    private static Process StartIdleServer(IReadOnlyDictionary<string, string>? environment = null)
    {
        var startInfo = new ProcessStartInfo("dotnet")
        {
            WorkingDirectory = AppContext.BaseDirectory,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        startInfo.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "RoslynTools.Mcp.dll"));
        foreach (var (name, value) in environment ?? new Dictionary<string, string>())
            startInfo.Environment[name] = value;

        var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("Failed to start the MCP server process.");
        _ = process.StandardError.ReadToEndAsync();
        return process;
    }

    private static void Stop(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                process.WaitForExit();
            }
        }
        catch (InvalidOperationException)
        {
            // The process already exited and released its handle.
        }
    }
}
