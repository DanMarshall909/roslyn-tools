using System.CommandLine;
using System.CommandLine.Parsing;
using RoslynTools.Core;

namespace RoslynTools.Tests.Infrastructure;

public class CommandExample
{
    [Fact]
    public void handles_rt_command_info_examples_parse_against_command_tree()
    {
        var parser = BuildParser();
        var failures = new List<string>();

        foreach (var (_, info) in App.CatalogCommands.OrderBy(c => c.Info.Name, StringComparer.Ordinal))
            foreach (var example in info.Examples)
            {
                var commandLine = StripExecutableName(example);
                var result = parser.Parse(commandLine);
                if (result.Errors.Count == 0)
                    continue;

                failures.Add(
                    $"{info.Name}: `{example}` => {string.Join("; ", result.Errors.Select(e => e.Message))}");
            }

        Assert.True(
            failures.Count == 0,
            "Invalid RtCommandInfo example(s):" + Environment.NewLine + string.Join(Environment.NewLine, failures));
    }

    private static RootCommand BuildParser()
    {
        var root = new RootCommand("Roslyn-based C# refactoring tool");

        var groups = App.GroupDescriptions.ToDictionary(
            kv => kv.Key,
            kv => new Command(kv.Key, kv.Value),
            StringComparer.Ordinal);

        foreach (var (build, info) in App.CatalogCommands)
        {
            if (info.Placement == CommandPlacement.RootOnly)
            {
                root.Subcommands.Add(build());
                continue;
            }

            groups[info.Category].Subcommands.Add(build());
            if (!groups.ContainsKey(info.Name))
                root.Subcommands.Add(build());
        }

        foreach (var group in groups.Values)
            root.Subcommands.Add(group);

        _ = App.RegisterGlobalOptions(root);

        return root;
    }

    private static string StripExecutableName(string example)
    {
        var trimmed = StripShellSuffix(example.Trim());
        if (trimmed.Equals("rt", StringComparison.OrdinalIgnoreCase))
            return string.Empty;

        return trimmed.StartsWith("rt ", StringComparison.OrdinalIgnoreCase)
            ? trimmed[3..]
            : trimmed;
    }

    private static string StripShellSuffix(string example)
    {
        var inQuote = false;
        for (var i = 0; i < example.Length; i++)
        {
            var ch = example[i];
            if (ch == '"')
                inQuote = !inQuote;

            if (!inQuote && (ch == '#' || ch == '|'))
                return example[..i].TrimEnd();
        }

        return example;
    }
}
