using Microsoft.CodeAnalysis;

namespace RoslynTools.Services;

/// <summary>
/// Recognizes symbols that can be used without any source expression naming them, so that an empty
/// reference search is not evidence of death. find-unused reports them at low confidence and
/// delete-unreferenced refuses them; both read the rule here so the two cannot disagree.
/// </summary>
/// <remarks>
/// The rules follow the shape the compiler or framework requires, not just the member's name, except
/// where the language itself binds by name on any type.
/// </remarks>
internal static class ImplicitUse
{
    private const string NamespaceSeparator = ".";

    private const string InterpolatedStringHandlerAttribute =
        "System.Runtime.CompilerServices.InterpolatedStringHandlerAttribute";

    /// <summary>
    /// Members the compiler binds by name on any type: await, await using, await foreach, fixed,
    /// ranges, deconstruction patterns, and query expressions.
    /// </summary>
    private static readonly HashSet<string> LanguagePatternMethods = new(StringComparer.Ordinal)
    {
        "GetResult", "DisposeAsync", "GetAsyncEnumerator", "MoveNextAsync", "GetPinnableReference", "Slice",
        "Deconstruct",
        "Cast", "Where", "Select", "SelectMany", "Join", "GroupJoin", "GroupBy",
        "OrderBy", "OrderByDescending", "ThenBy", "ThenByDescending"
    };

    private static readonly HashSet<string> StringHandlerMethods = new(StringComparer.Ordinal)
    {
        "AppendLiteral", "AppendFormatted"
    };

    private static readonly HashSet<string> AsyncMethodBuilderMethods = new(StringComparer.Ordinal)
    {
        "Create", "Start", "SetStateMachine", "SetResult", "SetException", "AwaitOnCompleted", "AwaitUnsafeOnCompleted"
    };

    /// <summary>
    /// Attributes in the System namespaces that make the runtime call the member. Other System
    /// attributes describe a member and call nothing.
    /// </summary>
    private static readonly HashSet<string> ActivatingSystemAttributes = new(StringComparer.Ordinal)
    {
        "System.Runtime.InteropServices.UnmanagedCallersOnlyAttribute",
        "System.Runtime.InteropServices.ComRegisterFunctionAttribute",
        "System.Runtime.InteropServices.ComUnregisterFunctionAttribute",
        "System.Runtime.Serialization.OnSerializingAttribute",
        "System.Runtime.Serialization.OnSerializedAttribute",
        "System.Runtime.Serialization.OnDeserializingAttribute",
        "System.Runtime.Serialization.OnDeserializedAttribute"
    };

    /// <summary>System namespaces that hold frameworks which find members through their attributes.</summary>
    private static readonly string[] ActivatingSystemNamespaces =
        ["System.Composition", "System.ComponentModel.Composition", "System.Web", "System.ServiceModel"];

    /// <summary>
    /// The <see cref="UnusedReason" /> explaining what may use the symbol, or null where only a source
    /// reference can.
    /// </summary>
    internal static string? ReasonFor(ISymbol symbol) =>
        symbol switch
        {
            INamedTypeSymbol type => IsActivatedType(type) ? UnusedReason.FrameworkAttribute : null,
            IMethodSymbol method when IsCompilerPattern(method) => UnusedReason.CompilerPattern,
            IMethodSymbol method when HasActivatingAttribute(method) => UnusedReason.FrameworkAttribute,
            IMethodSymbol method when IsControllerAction(method) => UnusedReason.ControllerAction,
            _ => null
        };

    private static bool IsActivatedType(INamedTypeSymbol type) =>
        HasActivatingAttribute(type) || type.GetMembers().OfType<IMethodSymbol>().Any(HasActivatingAttribute);

    private static bool IsCompilerPattern(IMethodSymbol method)
    {
        if (LanguagePatternMethods.Contains(method.Name))
        {
            return true;
        }

        if (method.ContainingType is not { } type)
        {
            return false;
        }

        return method.Name switch
        {
            "Dispose" => type.IsRefLikeType && method.Parameters.IsEmpty,
            "PrintMembers" => type.IsRecord,
            "Add" => IsEnumerable(method.IsExtensionMethod ? method.Parameters[0].Type : type),
            _ when StringHandlerMethods.Contains(method.Name) => type.GetAttributes().Any(attribute =>
                attribute.AttributeClass?.ToDisplayString() == InterpolatedStringHandlerAttribute),
            _ => AsyncMethodBuilderMethods.Contains(method.Name) && IsAsyncMethodBuilder(type)
        };
    }

    private static bool IsEnumerable(ITypeSymbol type) =>
        type.SpecialType == SpecialType.System_Collections_IEnumerable
        || type.AllInterfaces.Any(contract => contract.SpecialType == SpecialType.System_Collections_IEnumerable);

    /// <summary>
    /// A builder is recognized by the members the language requires of it. The attribute naming it can
    /// sit on the task-like type or on any single method, so it is no better a test.
    /// </summary>
    private static bool IsAsyncMethodBuilder(INamedTypeSymbol type) =>
        !type.GetMembers("SetStateMachine").IsEmpty && !type.GetMembers("AwaitOnCompleted").IsEmpty;

    private static bool IsControllerAction(IMethodSymbol method) =>
        method is { DeclaredAccessibility: Accessibility.Public, IsStatic: false, ContainingType: { } type }
        && FindUnusedService.InheritsFrom(type, "ControllerBase");

    private static bool HasActivatingAttribute(ISymbol symbol) =>
        symbol.GetAttributes().Any(attribute => IsActivating(attribute.AttributeClass));

    /// <summary>
    /// Whether the attribute, or one it derives from, comes from a referenced framework. A repository's
    /// own subclass of a test framework's attribute activates a method just as the original does.
    /// </summary>
    private static bool IsActivating(INamedTypeSymbol? attribute)
    {
        for (var current = attribute; current is not null; current = current.BaseType)
        {
            if (current.Locations.Any(location => location.IsInMetadata) && BelongsToActivatingFramework(current))
            {
                return true;
            }
        }

        return false;
    }

    private static bool BelongsToActivatingFramework(INamedTypeSymbol attribute)
    {
        if (ActivatingSystemAttributes.Contains(attribute.ToDisplayString()))
        {
            return true;
        }

        var containingNamespace = attribute.ContainingNamespace.ToDisplayString();
        return !IsWithin(containingNamespace, "System")
               || ActivatingSystemNamespaces.Any(root => IsWithin(containingNamespace, root));
    }

    private static bool IsWithin(string candidate, string root) =>
        candidate == root
        || candidate.StartsWith(root + NamespaceSeparator, StringComparison.Ordinal);
}
