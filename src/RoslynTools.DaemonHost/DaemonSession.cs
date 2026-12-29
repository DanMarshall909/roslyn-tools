using System.Runtime.InteropServices;

namespace RoslynTools.Daemon;

/// <summary>
///     Moves the daemon into a session of its own on Linux and macOS. Left in its starter's
///     session it shares that command's terminal and process group, so Ctrl+C, closing the
///     terminal, or an agent ending the finished command would end the daemon every other
///     client is using.
/// </summary>
internal static class DaemonSession
{
    private const int Failed = -1;

    /// <summary>Returns null once the daemon leads its own session, or why it could not.</summary>
    internal static string? LeaveStarter()
    {
        // Windows has no sessions of this kind.
        if (OperatingSystem.IsWindows())
        {
            return null;
        }

        try
        {
            // Refused only for a process that already leads a group: one run directly by a shell
            // or a service manager, which is theirs to end.
            return setsid() == Failed
                ? $"setsid failed with error {Marshal.GetLastPInvokeError()}"
                : null;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return ex.Message;
        }
    }

    [DllImport("libc", SetLastError = true)]
    private static extern int setsid();
}
