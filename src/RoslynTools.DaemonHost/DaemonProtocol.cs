using System.Text.Json;

namespace RoslynTools.Daemon;

/// <summary>JSON settings for reading the daemon's state file.</summary>
internal static class DaemonProtocol
{
    internal static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };
}
