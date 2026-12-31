using System.Text.Json.Serialization;

namespace RoslynTools.Services;

/// <summary>
///     Compact session-start summary shared by CLI <c>rt prime</c> and the MCP
///     <c>prime</c> tool: no MSBuild, no solution load.
///     JSON mode targets &lt; 400 tokens.
/// </summary>
/// <remarks>
///     Both hosts build the same primer. An MCP agent cannot run the <c>rt</c> commands, so the
///     primer also names the tools to call in their place; an MCP host then drops any name it does
///     not offer. The names are plain words: text that needs JSON escaping would cost every
///     session several tokens a character.
/// </remarks>
internal sealed record PrimeResult(
    [property: JsonPropertyName("gate")] string Gate,
    [property: JsonPropertyName("entry")] string Entry,
    [property: JsonPropertyName("note")] string Note,
    [property: JsonPropertyName("hotCommands")] IReadOnlyList<string> HotCommands,
    [property: JsonPropertyName("mcpNote")] string McpNote,
    [property: JsonPropertyName("mcpTools")] IReadOnlyList<string> McpTools);
