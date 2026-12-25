using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace RoslynTools.Services;

/// <summary>
/// Finds the projects that discover types reflectively, and says which types such a discovery could
/// construct. A type it could construct is doubted rather than excluded: the caller decides what an
/// uncertain finding means, and hiding it would only trade a false positive for a false negative.
/// </summary>
internal sealed class ReflectiveTypeUse
{
    /// <summary>
    /// Container and framework calls that register whatever an assembly walk finds, so any
    /// instantiable type within reach may be a live registration.
    /// </summary>
    private static readonly HashSet<string> AssemblyScanSelectors = new(StringComparer.Ordinal)
    {
        "FromAssembly", "FromAssemblyOf", "FromAssemblies", "FromAssembliesOf", "AddClasses",
        "FromCallingAssembly", "FromEntryAssembly", "FromExecutingAssembly", "FromApplicationDependencies",
        "ApplyConfigurationsFromAssembly", "RegisterAssemblyTypes",
        "RegisterServicesFromAssembly", "RegisterServicesFromAssemblies", "RegisterServicesFromAssemblyContaining",
        "AddValidatorsFromAssembly", "AddValidatorsFromAssemblies", "AddValidatorsFromAssemblyContaining"
    };

    /// <summary>
    /// Reflection methods that construct or discover types without naming them. A hand-rolled
    /// registry (rt's own IRtCommand discovery is one) leaves no source reference either.
    /// </summary>
    private static readonly HashSet<string> ReflectiveMethods = new(StringComparer.Ordinal)
    {
        "GetTypes", "GetExportedTypes", "CreateInstance", "IsAssignableFrom"
    };

    private static readonly HashSet<string> ReflectiveProperties = new(StringComparer.Ordinal)
    {
        "DefinedTypes", "ExportedTypes"
    };

    private readonly HashSet<ProjectId> _withinAssemblyScan = [];

    private readonly HashSet<ProjectId> _reflecting = [];

    private readonly HashSet<ProjectId> _referencedByReflecting = [];

    private ReflectiveTypeUse()
    {
    }

    /// <summary>
    /// A scan can walk any assembly the scanning project references, so each finding covers those
    /// projects as well as the one containing the call.
    /// </summary>
    internal static async Task<ReflectiveTypeUse> FindAsync(Solution solution, CancellationToken cancellationToken)
    {
        var use = new ReflectiveTypeUse();
        var graph = solution.GetProjectDependencyGraph();
        foreach (var project in solution.Projects)
        {
            var (scans, reflects) = await ClassifyAsync(project, cancellationToken);
            var referenced = graph.GetProjectsThatThisProjectTransitivelyDependsOn(project.Id);
            if (scans)
            {
                use._withinAssemblyScan.Add(project.Id);
                use._withinAssemblyScan.UnionWith(referenced);
            }

            if (reflects)
            {
                use._reflecting.Add(project.Id);
                use._referencedByReflecting.UnionWith(referenced);
            }
        }

        return use;
    }

    /// <summary>
    /// The <see cref="UnusedReason" /> explaining how a type in the project could be constructed
    /// without being named, or null when it could not. Bare reflection in another project counts only
    /// for a type with a base type or interface, because that is what such code selects by; doubting
    /// every type it can reach would leave nothing reportable in a solution with one such call.
    /// </summary>
    internal string? ReasonFor(INamedTypeSymbol type, ProjectId projectId)
    {
        if (type.TypeKind != TypeKind.Class || type.IsAbstract || type.IsStatic)
        {
            return null;
        }

        if (_withinAssemblyScan.Contains(projectId))
        {
            return UnusedReason.AssemblyScan;
        }

        var reachable = _reflecting.Contains(projectId)
                        || (_referencedByReflecting.Contains(projectId) && HasContract(type));
        return reachable ? UnusedReason.ReflectiveDiscovery : null;
    }

    private static bool HasContract(INamedTypeSymbol type) =>
        !type.AllInterfaces.IsEmpty || type.BaseType is { SpecialType: not SpecialType.System_Object };

    private static async Task<(bool Scans, bool Reflects)> ClassifyAsync(
        Project project,
        CancellationToken cancellationToken)
    {
        var reflects = false;
        foreach (var document in project.Documents)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var root = await document.GetSyntaxRootAsync(cancellationToken);
            if (root is null)
            {
                continue;
            }

            foreach (var node in root.DescendantNodes())
            {
                switch (node)
                {
                    // An assembly scan outranks bare reflection, so the rest of the project cannot
                    // change the answer. The reverse is not true: stopping at the first reflective
                    // call would make the reported reason depend on document order.
                    case InvocationExpressionSyntax invocation when InvokedName(invocation) is { } invoked:
                        if (AssemblyScanSelectors.Contains(invoked))
                        {
                            return (true, reflects);
                        }

                        reflects |= ReflectiveMethods.Contains(invoked);
                        break;
                    case MemberAccessExpressionSyntax access:
                        reflects |= ReflectiveProperties.Contains(access.Name.Identifier.ValueText);
                        break;
                }
            }
        }

        return (false, reflects);
    }

    /// <summary>
    /// The simple name an invocation calls — <c>Bar</c> for both <c>Bar()</c> and <c>Foo.Bar()</c> —
    /// or null where the callee is not a name at all, such as an invoked delegate expression.
    /// </summary>
    private static string? InvokedName(InvocationExpressionSyntax invocation) =>
        invocation.Expression switch
        {
            IdentifierNameSyntax identifier => identifier.Identifier.ValueText,
            GenericNameSyntax generic => generic.Identifier.ValueText,
            MemberAccessExpressionSyntax { Name: { } name } => name.Identifier.ValueText,
            MemberBindingExpressionSyntax { Name: { } name } => name.Identifier.ValueText,
            _ => null
        };
}
