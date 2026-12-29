using System.Runtime.InteropServices;

namespace RoslynTools.Daemon.Rpc;

/// <summary>
///     Keeps this process's own stdin, stdout and stderr out of a child on Windows. A daemon that
///     inherited them would hold a caller's pipe open, so whoever reads this process's output to
///     the end would wait until the daemon exits.
/// </summary>
internal sealed class StandardHandleInheritance : IDisposable
{
    private const uint InheritFlag = 1;
    private const int StandardInput = -10;
    private const int StandardOutput = -11;
    private const int StandardError = -12;
    private static readonly int[] StandardHandles = [StandardInput, StandardOutput, StandardError];

    private readonly List<nint> _cleared = [];

    private StandardHandleInheritance()
    {
    }

    internal static StandardHandleInheritance Suspend()
    {
        var suspension = new StandardHandleInheritance();
        if (!OperatingSystem.IsWindows())
        {
            return suspension;
        }

        foreach (var handle in StandardHandles.Select(GetStdHandle).Distinct())
        {
            if (GetHandleInformation(handle, out var flags)
                && (flags & InheritFlag) != 0
                && SetHandleInformation(handle, InheritFlag, 0))
            {
                suspension._cleared.Add(handle);
            }
        }

        return suspension;
    }

    public void Dispose()
    {
        foreach (var handle in _cleared)
        {
            SetHandleInformation(handle, InheritFlag, InheritFlag);
        }

        _cleared.Clear();
    }

    [DllImport("kernel32.dll")]
    private static extern nint GetStdHandle(int standardHandle);

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetHandleInformation(nint handle, out uint flags);

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetHandleInformation(nint handle, uint mask, uint flags);
}
