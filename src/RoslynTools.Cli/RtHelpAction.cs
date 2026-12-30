using System.CommandLine;
using System.CommandLine.Help;
using System.CommandLine.Invocation;
using System.CommandLine.Parsing;
using RoslynTools.Core;

namespace RoslynTools;

/// <summary>
///     rt's <c>--help</c> action. System.CommandLine 3 no longer exposes a customisable help
///     layout, so rt renders its own help for the root, category groups and catalogued commands,
///     and delegates everything else to the default <see cref="HelpAction" />.
/// </summary>
internal sealed class RtHelpAction(HelpAction fallback) : SynchronousCommandLineAction
{
    public override bool ClearsParseErrors => true;

    public override int Invoke(ParseResult parseResult)
    {
        if (App.TryRenderHelp(parseResult))
            return 0;
        return fallback.Invoke(parseResult);
    }

    /// <summary>Writes an <c>Options:</c> table for the command, including inherited recursive options.</summary>
    internal static void RenderOptionsSection(CommandResult commandResult)
    {
        var rows = CollectOptions(commandResult)
            .Select(option => (Left: FormatOptionName(option), Right: FormatOptionDescription(option)))
            .ToList();
        if (rows.Count == 0)
            return;

        var width = rows.Max(row => row.Left.Length) + 2;
        RtConsole.WriteLine(RtOutputContext.Ui, "Options:");
        // Descriptions and default values are plain text. Without a colour, Ui reads "[default: x]" as markup.
        foreach (var (left, right) in rows)
            RtConsole.WriteLine(RtOutputContext.None, $"  {left.PadRight(width)}{right}");
        RtConsole.WriteLine(RtOutputContext.Ui);
    }

    private static IEnumerable<Option> CollectOptions(CommandResult commandResult)
    {
        var seen = new HashSet<Option>();
        foreach (var option in commandResult.Command.Options)
        {
            if (!option.Hidden && seen.Add(option))
                yield return option;
        }

        for (var parent = commandResult.Parent as CommandResult; parent is not null; parent = parent.Parent as CommandResult)
        {
            foreach (var option in parent.Command.Options)
            {
                if (option.Recursive && !option.Hidden && seen.Add(option))
                    yield return option;
            }
        }
    }

    private static string FormatOptionName(Option option)
    {
        var names = option.AllAliases()
            .OrderBy(name => name.Length)
            .ThenBy(name => name, StringComparer.Ordinal);
        var text = string.Join(", ", names);
        if (option.ValueType == typeof(bool) || option.ValueType == typeof(bool?) || option.Arity.MaximumNumberOfValues == 0)
            return text;

        var helpName = option.HelpName ?? option.BareName();
        return $"{text} <{helpName}>";
    }

    private static string FormatOptionDescription(Option option)
    {
        var description = option.Description ?? string.Empty;
        if (option.Required)
            description += " (REQUIRED)";
        else if (option.HasDefaultValue && option.ValueType != typeof(bool))
        {
            var value = option.GetDefaultValue();
            if (value is not null && !(value is string s && s.Length == 0))
                description += $" [default: {value}]";
        }

        return description;
    }
}
