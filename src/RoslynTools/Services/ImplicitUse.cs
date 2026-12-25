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

    /// <summary>
    /// Members the compiler calls without arguments. Roslyn's reference search finds them for a plain
    /// foreach or await, but not for a spread, a deconstructing foreach, await using, or await foreach.
    /// </summary>
    private static readonly HashSet<string> ParameterlessPatternMethods = new(StringComparer.Ordinal)
    {
        "GetEnumerator", "MoveNext", "GetAwaiter"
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
    /// Attributes in descriptive System namespaces that still make the runtime call the member.
    /// </summary>
    private static readonly HashSet<string> ActivatingSystemAttributes = new(StringComparer.Ordinal)
    {
        "System.Runtime.InteropServices.UnmanagedCallersOnlyAttribute",
        "System.Runtime.InteropServices.ComRegisterFunctionAttribute",
        "System.Runtime.InteropServices.ComUnregisterFunctionAttribute"
    };

    /// <summary>
    /// System namespaces that hold frameworks which find members through their attributes: composition,
    /// serializers, web and service hosts, object mappers, and PowerShell.
    /// </summary>
    private static readonly string[] ActivatingSystemNamespaces =
    [
        "System.Composition", "System.ComponentModel.Composition", "System.ComponentModel.DataAnnotations",
        "System.Management.Automation", "System.Runtime.Serialization", "System.ServiceModel",
        "System.Text.Json.Serialization", "System.Web", "System.Xml.Serialization"
    ];

    /// <summary>
    /// Namespaces whose types the compiler looks up by name. A project targeting an older framework
    /// declares the missing ones itself, for example <c>IsExternalInit</c>.
    /// </summary>
    private static readonly HashSet<string> CompilerTypeNamespaces = new(StringComparer.Ordinal)
    {
        "System", "System.Diagnostics.CodeAnalysis", "System.Runtime.CompilerServices"
    };

    /// <summary>Base types whose public methods a web framework calls, and whose subclasses it finds.</summary>
    private static readonly string[] ConventionBaseTypes = ["ControllerBase", "Hub", "PageModel", "ViewComponent"];

    /// <summary>Methods a web host calls by name, with the type their first parameter must have.</summary>
    private static readonly Dictionary<string, string> HostConventionMethods = new(StringComparer.Ordinal)
    {
        ["Invoke"] = "HttpContext",
        ["InvokeAsync"] = "HttpContext",
        ["Configure"] = "IApplicationBuilder",
        ["ConfigureServices"] = "IServiceCollection"
    };

    /// <summary>
    /// The <see cref="UnusedReason" /> explaining what may use the symbol, or null where only a source
    /// reference can.
    /// </summary>
    internal static string? ReasonFor(ISymbol symbol) =>
        symbol switch
        {
            INamedTypeSymbol type => ReasonForType(type),
            IMethodSymbol method when IsCompilerPattern(method) => UnusedReason.CompilerPattern,
            IMethodSymbol or IPropertySymbol or IEventSymbol or IFieldSymbol when IsActivatedMember(symbol) =>
                UnusedReason.FrameworkAttribute,
            IMethodSymbol method when IsCalledByConvention(method) => UnusedReason.FrameworkConvention,
            _ => null
        };

    private static string? ReasonForType(INamedTypeSymbol type)
    {
        if (CompilerTypeNamespaces.Contains(type.ContainingNamespace.ToDisplayString()))
        {
            return UnusedReason.CompilerPattern;
        }

        if (HasActivatingAttribute(type) || DeclaresOrInheritsActivatedMethod(type))
        {
            return UnusedReason.FrameworkAttribute;
        }

        return InheritsConventionBase(type) ? UnusedReason.FrameworkConvention : null;
    }

    /// <summary>A test class can inherit every one of its tests, and a runner still finds it.</summary>
    private static bool DeclaresOrInheritsActivatedMethod(INamedTypeSymbol type)
    {
        for (var current = type; current is not null; current = current.BaseType)
        {
            if (current.GetMembers().OfType<IMethodSymbol>().Any(HasActivatingAttribute))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>An override is found through the attribute on the member it overrides.</summary>
    private static bool IsActivatedMember(ISymbol member)
    {
        for (var current = member; current is not null; current = FindUnusedService.OverriddenMember(current))
        {
            if (HasActivatingAttribute(current))
            {
                return true;
            }
        }

        return false;
    }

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
            _ when ParameterlessPatternMethods.Contains(method.Name) =>
                method.Parameters.Length == (method.IsExtensionMethod ? 1 : 0),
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

    private static bool IsCalledByConvention(IMethodSymbol method)
    {
        if (method.DeclaredAccessibility != Accessibility.Public)
        {
            return false;
        }

        if (!method.IsStatic && method.ContainingType is { } type && InheritsConventionBase(type))
        {
            return true;
        }

        return HostConventionMethods.TryGetValue(method.Name, out var firstParameterType)
               && method.Parameters.FirstOrDefault()?.Type.Name == firstParameterType;
    }

    private static bool InheritsConventionBase(INamedTypeSymbol type) =>
        ConventionBaseTypes.Any(baseType => FindUnusedService.InheritsFrom(type, baseType));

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
