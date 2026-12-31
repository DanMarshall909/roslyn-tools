namespace RoslynTools.Mcp;

/// <summary>
///     The guidance the handshake gives an agent before it has read any tool schema. A client
///     places it in the model's context once per session, so it states only the rules that hold
///     for every tool. Names in backticks are checked against the catalogue by the tests.
/// </summary>
internal static class McpServerInstructions
{
    // Each inspection tool with what it returns, in the order an agent usually needs them.
    private static readonly (string Tool, string Returns)[] Inspectors =
    [
        ("describe", "the signatures of a type"),
        ("source", "the code of a member"),
        ("relationships", "references, callers and implementations"),
        ("outline", "the shape of a file or namespace")
    ];

    /// <summary>
    ///     Builds the guidance for one host. Policy can hide tools, and an agent told to call a
    ///     hidden tool gets an unknown-tool error, so a tool is named only when
    ///     <paramref name="offers" /> says the host lists it. The rules that name no tool always stay.
    /// </summary>
    internal static string Build(Func<string, bool> offers)
    {
        var lines = new List<string>
        {
            "Roslyn Tools inspects and refactors C# using the compiler, not text matching. "
            + "Prefer it to reading or text-editing .cs files.",
            "- Pass `solution` as an absolute .sln or .slnx path to every tool that takes one."
        };

        if (offers("search_symbols"))
        {
            lines.Add("- Find a symbol with `search_symbols` and pass its fully qualified name to tools that take a symbol.");
        }

        var inspectors = Inspectors
            .Where(inspector => offers(inspector.Tool))
            .Select(inspector => $"`{inspector.Tool}` for {inspector.Returns}")
            .ToArray();
        if (inspectors.Length > 0)
        {
            lines.Add($"- Inspect with {string.Join(", ", inspectors)}.");
        }

        lines.Add(
            "- A tool that changes code only previews by default and writes nothing until told to apply. "
            + "For most tools that is the dry-run parameter set to false. Check the schema of the tool first, "
            + "because a few also need an apply or reviewed parameter.");

        if (offers("suggest_command"))
        {
            lines.Add("- When unsure which tool fits, call `suggest_command` with the task in plain English.");
        }

        if (offers("prime"))
        {
            lines.Add("- `prime` lists the tools to start with.");
        }

        // Joined with "\n" so the text does not depend on the line endings of this file's checkout.
        return string.Join('\n', lines);
    }
}
