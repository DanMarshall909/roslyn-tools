using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text;

namespace RoslynTools.Daemon.Rpc;

/// <summary>Per-user locations that every rt process agrees on to find the one engine.</summary>
internal static class DaemonStatePaths
{
    internal const string StateDirectoryEnvironmentVariable = "RT_STATE_DIR";
    private const int PipeNameHashLength = 16;

    internal static string Directory
    {
        get
        {
            var configured = Environment.GetEnvironmentVariable(StateDirectoryEnvironmentVariable);
            return Path.TrimEndingDirectorySeparator(Path.GetFullPath(
                string.IsNullOrWhiteSpace(configured)
                    ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".rt")
                    : configured));
        }
    }

    internal static string EngineLockFile => Path.Combine(Directory, "engine.lock");

    internal static string StartLockFile => Path.Combine(Directory, "daemon-start.lock");

    internal static string PipeName => CreatePipeName(Environment.UserName, Directory);

    internal static string CreatePipeName(string userName, string stateDirectory)
    {
        var directory = OperatingSystem.IsWindows() ? stateDirectory.ToUpperInvariant() : stateDirectory;
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"{userName}\0{directory}"));
        return $"rt-daemon-{Convert.ToHexStringLower(hash)[..PipeNameHashLength]}";
    }
}

/// <summary>Creates daemon pipes that the operating system restricts to the current user.</summary>
internal static class DaemonPipes
{
    private const PipeOptions Options = PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly;

    internal static NamedPipeClientStream CreateClient(string pipeName) =>
        new(".", pipeName, PipeDirection.InOut, Options);

    internal static NamedPipeServerStream CreateServer(string pipeName) => new(
        pipeName,
        PipeDirection.InOut,
        NamedPipeServerStream.MaxAllowedServerInstances,
        PipeTransmissionMode.Byte,
        Options);
}
