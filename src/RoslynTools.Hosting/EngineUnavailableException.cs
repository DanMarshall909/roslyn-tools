namespace RoslynTools.Daemon.Rpc;

/// <summary>
///     Another rt process owns the engine and this one can neither use it nor take its place.
///     The message tells the user what to do, so hosts show it as it is.
/// </summary>
internal sealed class EngineUnavailableException : InvalidOperationException
{
    /// <summary>
    ///     How long to wait for another rt process. Longer than any normal refactoring or cold
    ///     load, and short enough that a stuck process ends in an answer.
    /// </summary>
    internal static readonly TimeSpan DefaultWaitLimit = TimeSpan.FromMinutes(10);

    public EngineUnavailableException()
    {
    }

    public EngineUnavailableException(string message)
        : base(message)
    {
    }

    public EngineUnavailableException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    internal static EngineUnavailableException StillHeld(string lockFile, TimeSpan waited) => new(
        $"Another rt process still holds '{lockFile}' after {waited.TotalMinutes:0.#} minutes. Nothing ran. "
        + "Finish or close that rt command, or run `rt maintainer daemon stop`, then try again.");

    internal static EngineUnavailableException AccessDenied(Exception innerException) => new(
        "The rt daemon is running with different privileges, for example from an elevated terminal, so this "
        + "process may not use it. Nothing ran. Run `rt maintainer daemon stop` from that terminal, then try again.",
        innerException);
}
