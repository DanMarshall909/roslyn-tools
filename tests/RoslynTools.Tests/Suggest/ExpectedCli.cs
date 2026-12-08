namespace RoslynTools.Tests.Suggest;

/// <summary>
/// Expected rendering of CLI arguments in suggested invocations. Windows paths contain
/// '\', which the suggestion renderer single-quotes for PowerShell; plain POSIX paths
/// stay bare. Arguments containing a quote are outside what these tests use.
/// </summary>
internal static class ExpectedCli
{
    internal static string Argument(string value) =>
        value.All(character => char.IsAsciiLetterOrDigit(character) || "_./-:".Contains(character))
        && (OperatingSystem.IsWindows() || !value.Contains(':'))
            ? value
            : $"'{value}'";
}
