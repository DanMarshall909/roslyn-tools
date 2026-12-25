namespace RoslynTools.Daemon.Rpc;

/// <summary>
///     Machine-wide exclusive ownership backed by an open file handle. The operating system
///     releases it when the owner exits or crashes, so a lease can never go stale.
/// </summary>
internal sealed class ExclusiveFileLease : IDisposable
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(50);
    private readonly FileStream _handle;

    private ExclusiveFileLease(FileStream handle) => _handle = handle;

    /// <summary>Takes the lease now, or returns null when another owner holds it.</summary>
    internal static ExclusiveFileLease? TryAcquire(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        try
        {
            return new ExclusiveFileLease(new FileStream(
                path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None));
        }
        catch (IOException exception) when (exception is not (FileNotFoundException
                                                or DirectoryNotFoundException
                                                or PathTooLongException))
        {
            return null;
        }
    }

    /// <summary>
    ///     Waits for the lease. <paramref name="whileHeld" /> runs before each wait so the caller
    ///     can ask the owner to give it up.
    /// </summary>
    internal static async Task<ExclusiveFileLease> AcquireAsync(
        string path,
        Func<CancellationToken, Task>? whileHeld = null,
        CancellationToken cancellationToken = default)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (TryAcquire(path) is { } lease)
            {
                return lease;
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
}
