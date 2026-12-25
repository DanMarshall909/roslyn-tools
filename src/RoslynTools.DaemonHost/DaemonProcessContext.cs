using RoslynTools.Daemon.Rpc;

namespace RoslynTools.Daemon;

/// <summary>Runs one operation in its client's directory, then returns to the daemon's own.</summary>
internal sealed class DaemonProcessContext : IDaemonProcessContext
{
    public IDisposable Enter(string? workingDirectory)
    {
        if (Directory.Exists(workingDirectory))
        {
            Environment.CurrentDirectory = workingDirectory;
        }

        return new Restore();
    }

    private sealed class Restore : IDisposable
    {
        // Staying in a client's directory would stop its owner deleting it on Windows.
        public void Dispose() => Environment.CurrentDirectory = DaemonStatePaths.Directory;
    }
}
