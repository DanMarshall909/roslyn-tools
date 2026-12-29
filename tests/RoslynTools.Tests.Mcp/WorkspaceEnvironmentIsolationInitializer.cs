using System.Runtime.CompilerServices;

using RoslynTools.Tests;

namespace RoslynTools.Tests.Mcp;

/// <summary>
///     Applies <see cref="WorkspaceEnvironmentIsolation" /> to this test process before any MCP
///     test runs. The referenced core test assembly's own initializer would run too late: only
///     when one of its types is first used.
/// </summary>
internal static class WorkspaceEnvironmentIsolationInitializer
{
    [ModuleInitializer]
    internal static void Initialize() => WorkspaceEnvironmentIsolation.Ensure();
}
