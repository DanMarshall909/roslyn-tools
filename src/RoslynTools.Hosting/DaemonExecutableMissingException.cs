namespace RoslynTools.Daemon.Rpc;

/// <summary>There is no rt beside this host, so it can use a running daemon but not start one.</summary>
internal sealed class DaemonExecutableMissingException : InvalidOperationException
{
    public DaemonExecutableMissingException()
    {
    }

    public DaemonExecutableMissingException(string message)
        : base(message)
    {
    }

    public DaemonExecutableMissingException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    internal static DaemonExecutableMissingException LookedIn(IEnumerable<string> directories) => new(
        "Cannot find the rt executable that runs the shared daemon. The MCP host and rt must be installed in "
        + $"the same folder. Looked in: {string.Join(", ", directories)}.");
}
