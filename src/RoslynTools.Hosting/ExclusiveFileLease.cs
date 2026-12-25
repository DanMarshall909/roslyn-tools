using System.Diagnostics;

namespace RoslynTools.Daemon.Rpc;

/// <summary>
///     Machine-wide exclusive ownership backed by an open file handle. The operating system
///     releases it when the owner exits or crashes, so a lease can never go stale.
/// </summary>
internal sealed class ExclusiveFileLease : IDisposable
{
    private const int WindowsSharingViolation = unchecked((int)0x80070020);
    private const int WindowsLockViolation = unchecked((int)0x80070021);
    private const int LinuxWouldBlock = 11;
    private const int MacWouldBlock = 35;
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(50);
    private readonly FileStream _handle;

    private ExclusiveFileLease(FileStream handle) => _handle = handle;

    /// <summary>
    ///     Takes the lease now, or returns null when another owner holds it. Any other failure to
    ///     open the file is thrown: reading it as "held" would make callers wait for nobody.
    /// </summary>
    internal static ExclusiveFileLease? TryAcquire(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        try
        {
            return new ExclusiveFileLease(new FileStream(
                path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None));
        }
        catch (IOException exception) when (IsHeldByAnother(exception))
        {
            return null;
        }
    }

    /// <summary>
    ///     Waits for the lease, up to <paramref name="limit" />. <paramref name="whileHeld" /> runs
    ///     before each wait so the caller can ask the owner to give it up.
    /// </summary>
    internal static async Task<ExclusiveFileLease> AcquireAsync(
        string path,
        TimeSpan limit,
        Func<CancellationToken, Task>? whileHeld = null,
        CancellationToken cancellationToken = default)
    {
        var waited = Stopwatch.StartNew();
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (TryAcquire(path) is { } lease)
            {
                return lease;
            }

            if (waited.Elapsed >= limit)
            {
                throw EngineUnavailableException.StillHeld(path, limit);
            }

            if (whileHeld is not null)
            {
                await whileHeld(cancellationToken);
            }

            await Task.Delay(PollInterval, cancellationToken);
        }
    }

    internal static bool IsHeld(string path)
    {
        using var probe = TryAcquire(path);
        return probe is null;
    }

    public void Dispose() => _handle.Dispose();

    private static bool IsHeldByAnother(IOException exception)
    {
        if (OperatingSystem.IsWindows())
        {
            return exception.HResult is WindowsSharingViolation or WindowsLockViolation;
        }

        return exception.HResult == (OperatingSystem.IsLinux() ? LinuxWouldBlock : MacWouldBlock);
    }
}
