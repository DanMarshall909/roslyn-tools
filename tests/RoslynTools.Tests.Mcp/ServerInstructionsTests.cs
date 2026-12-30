using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.DependencyInjection;
using RoslynTools.Core;
using RoslynTools.Core.CommandDescriptors;
using RoslynTools.Mcp.Tools;
using Shouldly;

namespace RoslynTools.Tests.Mcp;

/// <summary>
///     The handshake tells an agent how to call the tools before it reads any schema. These tests
///     keep that guidance present and true to the catalogue.
/// </summary>
public sealed partial class ServerInstructionsTests
{
    private static readonly string[] GuidedTools =
    [
        "prime",
        "suggest_command",
        "search_symbols",
        "describe",
        "source",
        "outline",
        "relationships"
    ];

    [Theory]
    [InlineData("2024-11-05")]
    [InlineData("2025-03-26")]
    [InlineData("2025-06-18")]
    [InlineData("2025-11-25")]
    public async Task handshake_tells_the_agent_the_calling_rules(string protocolVersion)
    {
        var instructions = await ReadInstructionsAsync(protocolVersion);

        instructions.ShouldNotBeNull("the initialize result should carry instructions");
        instructions.ShouldContain("absolute");
        instructions.ShouldContain("`solution`");
        instructions.ShouldContain("dry-run");
        instructions.ShouldContain("preview");
        foreach (var tool in GuidedTools)
        {
            instructions.ShouldContain($"`{tool}`");
        }
    }

    [Fact]
    public async Task instructions_name_only_tools_the_catalogue_offers()
    {
        var instructions = await ReadInstructionsAsync("2025-06-18");
        instructions.ShouldNotBeNull("the initialize result should carry instructions");

        // This host has no trusted repository, so it offers only what every MCP host offers.
        using var provider = McpTestHost.CreateProvider();
        var offered = provider.GetRequiredService<ToolRegistry>().GetTools()
            .Select(tool => tool.name)
            .ToHashSet(StringComparer.Ordinal);

        var named = BacktickedName().Matches(instructions)
            .Select(match => match.Groups[1].Value)
            .Where(name => name != "solution")
            .Distinct(StringComparer.Ordinal)
            .ToArray();

        named.ShouldNotBeEmpty();
        foreach (var name in named)
        {
            offered.ShouldContain(name, $"the instructions name '{name}', which this host does not offer");
        }
    }

    /// <summary>
    ///     The instructions say that most tools apply through a dry-run parameter and that a few
    ///     need an apply or reviewed parameter as well. This keeps both halves true of the schemas.
    /// </summary>
    [Fact]
    public void the_apply_controls_the_instructions_describe_are_the_ones_the_tools_take()
    {
        using var provider = McpTestHost.CreateProvider();
        var writers = provider.GetRequiredService<ApplicationCommandCatalog>().All
            .Where(descriptor => descriptor.McpVisible
                                 && descriptor.Port is not null
                                 && descriptor.Effects.HasFlag(CommandEffects.RepositoryWrite))
            .ToDictionary(
                descriptor => descriptor.ToolName,
                descriptor => ToolSchemaBuilder.Build(descriptor).inputSchema["properties"]
                    .ShouldBeOfType<Dictionary<string, Dictionary<string, object>>>(),
                StringComparer.Ordinal);

        writers.ShouldNotBeEmpty();
        foreach (var (tool, parameters) in writers)
        {
            (parameters.ContainsKey("dry-run") || parameters.ContainsKey("dryRun"))
                .ShouldBeTrue($"'{tool}' changes code but has no dry-run parameter");
        }

        writers.Values.ShouldContain(parameters => parameters.ContainsKey("apply"));
        writers.Values.ShouldContain(parameters => parameters.ContainsKey("reviewed"));
    }

    private static async Task<string?> ReadInstructionsAsync(string protocolVersion)
    {
        var request = JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0",
            id = 1,
            method = "initialize",
            @params = new
            {
                protocolVersion,
                capabilities = new { },
                clientInfo = new { name = "rt-instructions-test", version = "1.0" }
            }
        });
        var output = await McpProtocolHarness.RunAsync(request);
        var response = output.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries)[0];

        using var document = JsonDocument.Parse(response);
        return document.RootElement.GetProperty("result").TryGetProperty("instructions", out var instructions)
            ? instructions.GetString()
            : null;
    }

    [GeneratedRegex("`([a-z][a-z_]*)`")]
    private static partial Regex BacktickedName();
}
