using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text;

namespace RoslynTools.Daemon.Rpc;

/// <summary>Per-user locations that every rt process agrees on to find the one engine.</summary>
internal static class DaemonStatePaths
{
    internal const string StateDirectoryEnvironmentVariable = "RT_STATE_DIR";
    private const int PipeNameHashLength = 16;

    // The shortest limit of any supported system is macOS: 104 bytes with the terminator.
    private const int MaximumSocketPathBytes = 103;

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

    /// <summary>
    ///     Where the daemon listens: a pipe name on Windows, a socket path elsewhere. A bare name
    ///     there would depend on <c>TMPDIR</c>, which two terminals of one user need not share.
    /// </summary>
    internal static string PipeName => OperatingSystem.IsWindows()
        ? CreatePipeName(Environment.UserName, Directory)
        : CreateSocketPath(Environment.UserName, Directory);

    internal static string CreateSocketPath(string userName, string stateDirectory)
    {
        var path = Path.Combine(stateDirectory, "daemon.sock");
        return Encoding.UTF8.GetByteCount(path) <= MaximumSocketPathBytes
            ? path
            : $"/tmp/{CreatePipeName(userName, stateDirectory)}.sock";
    }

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

    /// <summary>
    ///     Stops new clients from connecting while accepted ones are still served. Outside Windows
    ///     the accepted connections keep the shared socket listening, so its path must go.
    /// </summary>
    internal static void StopListening(string pipeName)
    {
        if (!OperatingSystem.IsWindows() && Path.IsPathRooted(pipeName))
        {
            File.Delete(pipeName);
        }
    }
}
