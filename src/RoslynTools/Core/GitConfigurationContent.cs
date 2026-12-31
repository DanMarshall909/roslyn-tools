using System.Text;
using System.Text.RegularExpressions;

namespace RoslynTools.Core;

/// <summary>
///     Leaves the <c>branch</c> settings out of Git configuration. Git rewrites them whenever a branch is
///     created or pushed in any worktree of the repository, and nothing that a build reads uses them.
///     Where the text is ambiguous it is kept.
/// </summary>
internal static partial class GitConfigurationContent
{
    private const byte EntryEnd = 0;
    private const int FieldsForEachEntry = 3;
    private static readonly byte[] BranchKeyPrefix = Encoding.ASCII.GetBytes("branch.");

    /// <summary>
    ///     Removes the branch sections from the content of a configuration file. A heading counts only when it
    ///     is alone on its line, because another section can follow it there.
    /// </summary>
    internal static byte[] WithoutBranchSections(byte[] content)
    {
        // Latin-1 maps every byte to one character and back, so no content is lost.
        var kept = new StringBuilder(content.Length);
        var inBranchSection = false;
        var isContinued = false;
        var text = Encoding.Latin1.GetString(content);
        for (var start = 0; start < text.Length;)
        {
            var newline = text.IndexOf('\n', start);
            var end = newline < 0 ? text.Length : newline + 1;
            var line = text[start..end];
            start = end;
            if (line.AsSpan().TrimStart() is ['[', ..])
            {
                // The text after a line that ends with a backslash can be a value and not a heading.
                inBranchSection = BranchHeading().IsMatch(line) && (inBranchSection || !isContinued);
            }

            if (!inBranchSection)
                kept.Append(line);
            isContinued = line.AsSpan().TrimEnd("\r\n") is [.., '\\'];
        }

        return Encoding.Latin1.GetBytes(kept.ToString());
    }

    /// <summary>
    ///     Removes the branch settings from the output of
    ///     <c>git config --show-scope --show-origin --null --list</c>, or returns null when the output does
    ///     not have that form.
    /// </summary>
    internal static byte[]? WithoutBranchEntries(byte[] output)
    {
        using var kept = new MemoryStream(output.Length);
        var entryStart = 0;
        var fieldStart = 0;
        var field = 0;
        for (var index = 0; index < output.Length; index++)
        {
            if (output[index] != EntryEnd)
                continue;
            if (++field == FieldsForEachEntry)
            {
                if (!output.AsSpan(fieldStart, index - fieldStart).StartsWith(BranchKeyPrefix))
                    kept.Write(output, entryStart, index + 1 - entryStart);
                entryStart = index + 1;
                field = 0;
            }

            fieldStart = index + 1;
        }

        return entryStart == output.Length ? kept.ToArray() : null;
    }

    [GeneratedRegex("""^\s*\[\s*branch(\s+"([^"\\]|\\.)*"|\.[^\]\s]*)?\s*\]\s*([#;][^\r\n]*)?\s*$""", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex BranchHeading();
}
