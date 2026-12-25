using System.Security.Cryptography;
using System.Text;

namespace RoslynTools.Daemon.Rpc;

/// <summary>
///     Identifies the rt build in a folder by its contents, so a client can tell a daemon left
///     over from an earlier build from the one it would start itself.
/// </summary>
internal static class DaemonBuild
{
    private const int IdentityLength = 16;

    // A single-file rt holds the assemblies; otherwise they lie beside it.
    private static readonly string[] Files =
    [
        "rt.exe",
        "rt",
        "rt.dll",
        "RoslynTools.dll",
        "RoslynTools.Adapters.dll",
        "RoslynTools.DaemonHost.dll",
        "RoslynTools.Hosting.dll"
    ];

    private static readonly Lock CacheGate = new();
    private static (string Stamp, string Identity)? _cache;

    /// <summary>The build a daemon started now would have, or null when this host cannot start one.</summary>
    internal static string? Installed()
    {
        try
        {
            return DaemonLauncher.FindDaemon() is { } command ? Identify(command.Directory) : null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // An installation being replaced right now cannot be compared. Use the daemon there is.
            return null;
        }
    }

    internal static string? Identify(string directory)
    {
        var files = Files
            .Select(name => new FileInfo(Path.Combine(directory, name)))
            .Where(file => file.Exists)
            .ToArray();
        if (files.Length == 0)
        {
            return null;
        }

        // A long-lived MCP host asks on every call and its installation can change under it.
        var stamp = string.Join('\n', files.Select(file =>
            $"{file.FullName}|{file.Length}|{file.LastWriteTimeUtc.Ticks}"));
        lock (CacheGate)
        {
            if (_cache is { } cached && cached.Stamp == stamp)
            {
                return cached.Identity;
            }

            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            foreach (var file in files)
            {
                using var content = new FileStream(
                    file.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                hash.AppendData(Encoding.UTF8.GetBytes(file.Name));
                hash.AppendData(SHA256.HashData(content));
            }

            var identity = Convert.ToHexStringLower(hash.GetHashAndReset())[..IdentityLength];
            _cache = (stamp, identity);
            return identity;
        }
    }
}
