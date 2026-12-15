using System.Runtime.CompilerServices;

using RoslynTools.Core;

namespace RoslynTools.Tests;

/// <summary>
///     Removes inherited environment variables that make the read-only workspace cache refuse
///     reuse, once per test process and before any test runs. Reuse assertions then depend only
///     on what each test sets up, not on the shell that started the run: Claude Code worktree
///     sessions set <c>GIT_CEILING_DIRECTORIES</c>, for example, and git hooks set
///     <c>GIT_DIR</c>. A test that needs an override injects it through the fingerprint's
///     environment seam rather than the process environment.
/// </summary>
/// <remarks>
///     The removal happens in a module initializer, before any test thread starts, so no test
///     observes the process environment changing while it runs. Every test assembly whose
///     tests reach the workspace cache must call <see cref="Ensure" /> from its own module
///     initializer: a referenced assembly's initializer runs only when its code is first used.
/// </remarks>
public static class WorkspaceEnvironmentIsolation
{
    private static readonly object Lock = new();
    private static IReadOnlyList<string>? _removed;

    [ModuleInitializer]
    internal static void Initialize() => Ensure();

    /// <summary>
    ///     Removes the inherited overrides on first call; later calls do nothing.
    /// </summary>
    /// <returns>The variable names removed from this process.</returns>
    public static IReadOnlyList<string> Ensure()
    {
        lock (Lock)
        {
            return _removed ??= RemoveInheritedOverrides();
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
