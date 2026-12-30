namespace RoslynTools.Mcp;

/// <summary>
///     The guidance the handshake gives an agent before it has read any tool schema. A client
///     places it in the model's context once per session, so it states only the rules that hold
///     for every tool. Names in backticks are checked against the catalogue by the tests.
/// </summary>
internal static class McpServerInstructions
{
    // Joined with "\n" so the text does not depend on the line endings of this file's checkout.
    internal static string Text { get; } = string.Join(
        '\n',
        "Roslyn Tools inspects and refactors C# through the compiler's own model. "
        + "Prefer it to reading or text-editing .cs files.",
        "- Pass `solution` as an absolute .sln or .slnx path to every tool that takes one.",
        "- Find a symbol with `search_symbols`, then pass its fully qualified name to `describe`, "
        + "`source` or `relationships` (references, callers, implementations). "
        + "Use `outline` for the shape of a file or namespace.",
        "- A tool that changes code only previews by default and writes nothing until told to apply. "
        + "For most tools that is the dry-run parameter set to false. Check the tool's schema first, "
        + "because a few also need an apply or reviewed parameter.",
        "- When unsure which tool fits, call `suggest_command` with the task in plain English. "
        + "`prime` lists the tools to start with.");
}
