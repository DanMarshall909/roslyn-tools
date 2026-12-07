using RoslynTools.Core;
using RoslynTools.Core.CommandDescriptors;

namespace RoslynTools.Mcp.Tools;

/// <summary>Keeps MCP discovery and dispatch on the same runtime-authorized surface.</summary>
internal static class McpToolAvailability
{
    internal static bool IsAvailable(
        ApplicationCommandDescriptor descriptor,
        McpHostOptions hostOptions)
    {
        return IsAvailable(descriptor, hostOptions, new Lazy<bool>(() => hostOptions.CanDiscoverRepositoryWrites));
    }

    /// <summary>
    ///     Decides availability against one reading of repository trust. Reading trust runs Git for
    ///     every recorded worktree, so a caller checking many descriptors passes one shared reading.
    /// </summary>
    internal static bool IsAvailable(
        ApplicationCommandDescriptor descriptor,
        McpHostOptions hostOptions,
        Lazy<bool> canDiscoverTrustedWrites)
    {
        return descriptor.McpVisible
               && descriptor.Port is not null
               && descriptor.Audience == CommandAudience.Public
               && hostOptions.Configuration.Effective.Mcp.Allows(descriptor.ToolName)
               && (!descriptor.Effects.HasFlag(CommandEffects.RepositoryWrite)
                   || canDiscoverTrustedWrites.Value)
               && (!descriptor.Effects.HasFlag(CommandEffects.LocalStateWrite)
                   || canDiscoverTrustedWrites.Value)
               && (!descriptor.Effects.HasFlag(CommandEffects.ExternalWrite)
                   || descriptor.Definition?.Product.TrustRequirement
                   != TrustRequirement.ExplicitTrustedRepository
                   || canDiscoverTrustedWrites.Value);
    }
}
