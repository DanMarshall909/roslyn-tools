using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;

namespace RoslynTools.Mcp;

/// <summary>
///     Finds and watches the process that launched the MCP host, so the host can stop when its
///     client is gone even if something else still holds the host's stdin pipe open.
/// </summary>
internal static class ParentProcess
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(1);

    /// <summary>Returns the parent process ID, or <see langword="null" /> when it cannot be read.</summary>
    internal static int? TryGetParentId(int processId)
    {
        try
        {
            if (OperatingSystem.IsWindows())
                return WindowsParentId(processId);
            if (processId == Environment.ProcessId)
                return getppid();
            if (OperatingSystem.IsLinux())
                return LinuxParentId(processId);
        }
        catch (Exception exception) when (exception is Win32Exception
                                               or InvalidOperationException
                                               or ArgumentException
                                               or IOException
                                               or UnauthorizedAccessException
                                               or DllNotFoundException
                                               or EntryPointNotFoundException)
        {
        }

        return null;
    }

    /// <summary>
    ///     Completes when the watched process exits. Watches <paramref name="overrideProcessId" />
    ///     when given, otherwise this process's parent. Never completes when no process can be
    ///     identified, so an unknown parent never stops the host.
    /// </summary>
    /// <returns>The ID of the process that exited.</returns>
    internal static async Task<int?> WaitForExitAsync(
        int? overrideProcessId,
        CancellationToken cancellationToken)
    {
        var processId = overrideProcessId ?? TryGetParentId(Environment.ProcessId);
        if (processId is not { } watchedId || watchedId == Environment.ProcessId)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return null;
        }

        Process watched;
        DateTime? startTime;
        try
        {
            watched = Process.GetProcessById(watchedId);
            startTime = TryGetStartTime(watched);
        }
        catch (ArgumentException)
        {
            return watchedId;
        }

        using (watched)
        {
            // A parent started after this process is a reused ID: the real parent is already gone.
            if (overrideProcessId is null
                && startTime is { } parentStart
                && TryGetStartTime(Process.GetCurrentProcess()) is { } ownStart
                && parentStart > ownStart)
                return watchedId;

            if (OperatingSystem.IsWindows())
            {
                try
                {
                    await watched.WaitForExitAsync(cancellationToken);
                    return watchedId;
                }
                catch (Exception exception) when (exception is Win32Exception or InvalidOperationException)
                {
                }
            }

            while (true)
            {
                await Task.Delay(PollInterval, cancellationToken);
                if (!IsSameProcessAlive(watchedId, startTime))
                    return watchedId;
            }
        }
    }

    private static bool IsSameProcessAlive(int processId, DateTime? startTime)
    {
        try
        {
            using var process = Process.GetProcessById(processId);
            if (process.HasExited)
                return false;

            return startTime is null || TryGetStartTime(process) is not { } current || current == startTime;
        }
        catch (ArgumentException)
        {
            return false;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
        catch (Win32Exception)
        {
            return true;
        }
    }

    private static DateTime? TryGetStartTime(Process process)
    {
        try
        {
            return process.StartTime;
        }
        catch (Exception exception) when (exception is Win32Exception
                                               or InvalidOperationException
                                               or NotSupportedException)
        {
            return null;
        }
    }

    private static int? LinuxParentId(int processId)
    {
        var stat = File.ReadAllText($"/proc/{processId.ToString(CultureInfo.InvariantCulture)}/stat");
        // The command name in field 2 may contain spaces and parentheses; fields resume after the last ')'.
        var fields = stat[(stat.LastIndexOf(')') + 1)..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return fields.Length > 1
               && int.TryParse(fields[1], NumberStyles.None, CultureInfo.InvariantCulture, out var parentId)
            ? parentId
            : null;
    }

    private static int? WindowsParentId(int processId)
    {
        using var process = Process.GetProcessById(processId);
        var information = default(ProcessBasicInformation);
        var status = NtQueryInformationProcess(
            process.Handle,
            processInformationClass: 0,
            ref information,
            Marshal.SizeOf<ProcessBasicInformation>(),
            out _);
        return status == 0 ? checked((int)information.InheritedFromUniqueProcessId) : null;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessBasicInformation
    {
        internal IntPtr ExitStatus;
        internal IntPtr PebBaseAddress;
        internal IntPtr AffinityMask;
        internal IntPtr BasePriority;
        internal IntPtr UniqueProcessId;
        internal IntPtr InheritedFromUniqueProcessId;
    }

    [DllImport("ntdll.dll")]
    private static extern int NtQueryInformationProcess(
        IntPtr processHandle,
        int processInformationClass,
        ref ProcessBasicInformation processInformation,
        int processInformationLength,
        out int returnLength);

    [DllImport("libc")]
    private static extern int getppid();
}
