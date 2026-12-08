using System.CommandLine;

namespace RoslynTools;

/// <summary>
///     Option naming as rt publishes it. System.CommandLine 3 keeps the prefix in
///     <see cref="Symbol.Name" /> (<c>--solution</c>) and leaves it out of <see cref="Option.Aliases" />;
///     rt's descriptors, MCP schemas and parsed-option captures use the bare name (<c>solution</c>)
///     and list every spelling as an alias.
/// </summary>
internal static class RtOptionNames
{
    public static string BareName(this Option option) => option.Name.TrimStart('-', '/');

    public static IEnumerable<string> AllAliases(this Option option) =>
        option.Aliases.Prepend(option.Name).Distinct(StringComparer.Ordinal);
}
