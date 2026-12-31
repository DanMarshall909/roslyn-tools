namespace RoslynTools.Core;

/// <summary>What one capture found for each input, so that two captures can say which inputs differ.</summary>
internal sealed class WorkspaceInputStates(IReadOnlyDictionary<string, string> states)
    : IEquatable<WorkspaceInputStates>
{
    private readonly IReadOnlyDictionary<string, string> _states = states;

    /// <summary>Names the inputs that were added, removed or changed. Unknown when a capture has no states.</summary>
    internal static IReadOnlyList<string> Changed(WorkspaceInputStates? before, WorkspaceInputStates? after) =>
        before is null || after is null
            ? []
            : before._states.Keys
                .Union(after._states.Keys)
                .Where(input => before._states.GetValueOrDefault(input) != after._states.GetValueOrDefault(input))
                .Order(StringComparer.Ordinal)
                .ToArray();

    /// <summary>Two captures are equal when they found the same inputs in the same states.</summary>
    public bool Equals(WorkspaceInputStates? other) => other is not null && Changed(this, other).Count == 0;

    /// <inheritdoc cref="Equals(WorkspaceInputStates?)" />
    public override bool Equals(object? obj) => Equals(obj as WorkspaceInputStates);

    /// <summary>Uses only the number of inputs, so equal captures always have equal hash codes.</summary>
    public override int GetHashCode() => _states.Count;
}
