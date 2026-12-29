namespace RoslynTools.Core;

/// <summary>
///     Decides whether this process may load a workspace. Only one rt process at a time may
///     hold a loaded workspace, so a host waits for, or refuses, a load that would make two.
/// </summary>
internal interface IWorkspaceLoadAdmission
{
    /// <summary>Returns once this process may load; throws when this host must never load.</summary>
    Task EnsureAdmittedAsync(CancellationToken cancellationToken = default);
}
