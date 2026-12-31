using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using RoslynTools.Core.CommandDescriptors;
using RoslynTools.Mcp.Tools;
using RoslynTools.Services;
using Shouldly;

namespace RoslynTools.Tests.Mcp.Handlers;

public sealed class PrimeHandlerTests
{
    [Fact]
    public void prime_is_discoverable_with_an_empty_read_only_schema()
    {
        using var provider = McpTestHost.CreateProvider();

        var descriptor = provider.GetRequiredService<ApplicationCommandCatalog>().All
            .Single(candidate => candidate.ToolName == "prime");
        var tool = provider.GetRequiredService<ToolSchemaBuilder>().Build()
            .Single(candidate => candidate.name == "prime");

        descriptor.Port.ShouldBeOfType<PrimeOperation>();
        descriptor.Definition.ShouldBeSameAs(PrimeCommandDefinition.Definition);
        descriptor.ToolName.ShouldBe(PrimeCommandDefinition.Definition.Name);
        descriptor.WhenToUse.ShouldBe(PrimeCommandDefinition.Info.WhenToUse);
        tool.description.ShouldBe(PrimeCommandDefinition.Info.WhenToUse);
        tool.inputSchema["type"].ShouldBe("object");
        tool.inputSchema.ShouldNotContainKey("properties");
        tool.inputSchema.ShouldNotContainKey("required");
        tool.inputSchema.ShouldNotContainKey("oneOf");
        tool.annotations.readOnlyHint.ShouldBeTrue();
        tool.annotations.destructiveHint.ShouldBeFalse();
        tool.metadata["rt/effects"].ShouldBe(Array.Empty<string>());
        tool.metadata["rt/workspaceRequirement"].ShouldBe("None");
    }

    [Fact]
    public async Task prime_returns_the_shared_session_primer()
    {
        using var provider = McpTestHost.CreateProvider();
        using var arguments = JsonDocument.Parse("{}");

        var result = await provider.GetRequiredService<ToolRegistry>()
            .InvokeAsync("prime", arguments.RootElement);

        result.isError.ShouldBeFalse();
        using var payload = JsonDocument.Parse(result.content);
        var gate = payload.RootElement.GetProperty("gate").GetString();
        gate.ShouldNotBeNull();
        gate.ShouldContain("rt inspect outline/describe");
        var entry = payload.RootElement.GetProperty("entry").GetString();
        entry.ShouldNotBeNull();
        entry.ShouldContain("rt suggest");
        payload.RootElement.GetProperty("hotCommands").GetArrayLength().ShouldBe(6);
    }

    [Fact]
    public async Task prime_names_the_mcp_tools_to_call_in_place_of_the_rt_commands()
    {
        // This host has no trusted repository, so it offers only what every MCP host offers.
        using var provider = McpTestHost.CreateProvider();
        using var arguments = JsonDocument.Parse("{}");
        var registry = provider.GetRequiredService<ToolRegistry>();

        var result = await registry.InvokeAsync("prime", arguments.RootElement);

        result.isError.ShouldBeFalse(result.content);
        using var payload = JsonDocument.Parse(result.content);
        payload.RootElement.TryGetProperty("mcpNote", out var note)
            .ShouldBeTrue("prime should say how its rules apply over MCP");
        var noteText = note.GetString();
        noteText.ShouldNotBeNull();
        noteText.ShouldContain("absolute");
        noteText.ShouldContain("preview");
        payload.RootElement.TryGetProperty("mcpTools", out var tools)
            .ShouldBeTrue("prime should name MCP tools beside the CLI commands");

        var named = tools.EnumerateArray().Select(tool => tool.GetString()).ToArray();
        var offered = registry.GetTools().Select(tool => tool.name).ToArray();
        named.ShouldNotBeEmpty();
        named.ShouldBeUnique();
        foreach (var name in named)
        {
            offered.ShouldContain(name, $"prime names '{name}', which this host does not offer");
        }
    }

    [Fact]
    public async Task prime_mcp_guidance_needs_no_json_escaping_and_keeps_the_primer_small()
    {
        using var provider = McpTestHost.CreateProvider();
        using var arguments = JsonDocument.Parse("{}");

        var result = await provider.GetRequiredService<ToolRegistry>()
            .InvokeAsync("prime", arguments.RootElement);

        result.isError.ShouldBeFalse(result.content);
        using var payload = JsonDocument.Parse(result.content);
        // An escaped character reaches the agent as six, such as \u0022 for a quotation mark.
        payload.RootElement.GetProperty("mcpNote").GetRawText().ShouldNotContain("\\u");
        payload.RootElement.GetProperty("mcpTools").GetRawText().ShouldNotContain("\\u");
        // The primer targets under 400 tokens; four bytes a token is the usual estimate.
        Encoding.UTF8.GetByteCount(result.content).ShouldBeLessThan(1600);
    }
}
