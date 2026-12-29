using System.Runtime.CompilerServices;

using RoslynTools.Core;
using RoslynTools.Daemon.Rpc;

namespace RoslynTools.Tests;

/// <summary>
///     Removes inherited environment variables that make the read-only workspace cache refuse
///     reuse, once per test process and before any test runs. Reuse assertions then depend only
///     on what each test sets up, not on the shell that started the run: Claude Code worktree
///     sessions set <c>GIT_CEILING_DIRECTORIES</c>, for example, and git hooks set
///     <c>GIT_DIR</c>. A test that needs an override injects it through the fingerprint's
///     environment seam rather than the process environment.
///     It also switches the shared daemon off and gives the run a state directory of its own,
///     so neither the tests nor the rt processes they start can use, stop or wait for the
///     developer's daemon and engine lock.
/// </summary>
/// <remarks>
///     The removal happens in a module initializer, before any test thread starts, so no test
///     observes the process environment changing while it runs. Every test assembly whose
///     tests reach the workspace cache must call <see cref="Ensure" /> from its own module
///     initializer: a referenced assembly's initializer runs only when its code is first used.
/// </remarks>
public static class WorkspaceEnvironmentIsolation
{
    private const string DaemonDisabled = "0";
    private static readonly object Lock = new();
    private static IReadOnlyList<string>? _removed;

    /// <summary>The state directory of this test process; deleted when the process exits.</summary>
    internal static string StateDirectory { get; } = Path.Combine(
        Path.GetTempPath(),
        $"rt-test-state-{Environment.ProcessId}-{Guid.NewGuid():N}");

    [ModuleInitializer]
    internal static void Initialize() => Ensure();

    /// <summary>
    ///     Removes the inherited overrides and isolates the daemon on first call; later calls
    ///     do nothing.
    /// </summary>
    /// <returns>The variable names removed from this process.</returns>
    public static IReadOnlyList<string> Ensure()
    {
        lock (Lock)
        {
            if (_removed is null)
            {
                IsolateDaemon();
                _removed = RemoveInheritedOverrides();
            }

            return _removed;
        }
    }

    private static void IsolateDaemon()
    {
        Directory.CreateDirectory(StateDirectory);
        Environment.SetEnvironmentVariable(DaemonStatePaths.StateDirectoryEnvironmentVariable, StateDirectory);
        Environment.SetEnvironmentVariable(DaemonRuntime.ExperimentEnvironmentVariable, DaemonDisabled);
        AppDomain.CurrentDomain.ProcessExit += (_, _) => DeleteStateDirectory();
    }

    private static void DeleteStateDirectory()
    {
        try
        {
            TestDirectories.DeleteRecursive(StateDirectory);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // A process that is still closing may hold a file; the temp folder is cleaned anyway.
        }
    }

    private static string[] RemoveInheritedOverrides()
    {
        // The fingerprint matches override names case-insensitively, so remove every variant.
        var inherited = Environment.GetEnvironmentVariables()
            .Keys
            .OfType<string>()
            .Where(name => WorkspaceInputFingerprint.NonReusableEnvironmentOverrideNames.Contains(
                name,
                StringComparer.OrdinalIgnoreCase))
            .Order(StringComparer.Ordinal)
            .ToArray();
        foreach (var name in inherited)
            Environment.SetEnvironmentVariable(name, null);
        return inherited;
    }
}
