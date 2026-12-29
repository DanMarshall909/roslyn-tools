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
    /// <summary>Container calls that can register every class an assembly walk finds.</summary>
    private static readonly HashSet<string> WholeAssemblySelectors = new(StringComparer.Ordinal)
    {
        "FromAssembly", "FromAssemblyOf", "FromAssemblies", "FromAssembliesOf", "AddClasses",
        "FromCallingAssembly", "FromEntryAssembly", "FromExecutingAssembly", "FromApplicationDependencies",
        "RegisterAssemblyTypes"
    };

    /// <summary>Framework calls that take from an assembly only the classes implementing their own contract.</summary>
    private static readonly HashSet<string> ContractSelectors = new(StringComparer.Ordinal)
    {
        "ApplyConfigurationsFromAssembly",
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

    private readonly Reach _scan = new([], []);

    private readonly Reach _reflection = new([], []);

    private ReflectiveTypeUse()
    {
    }

    internal static async Task<ReflectiveTypeUse> FindAsync(Solution solution, CancellationToken cancellationToken)
    {
        var use = new ReflectiveTypeUse();
        var graph = solution.GetProjectDependencyGraph();
        foreach (var project in solution.Projects)
        {
            var discovery = await ClassifyAsync(project, cancellationToken);
            if (discovery.HasFlag(Discovery.WholeAssembly))
            {
                use._scan.EveryClass.Add(project.Id);
                use._scan.EveryClass.UnionWith(graph.GetProjectsThatThisProjectTransitivelyDependsOn(project.Id));
            }

            if (discovery.HasFlag(Discovery.Reflection))
            {
                use._reflection.EveryClass.Add(project.Id);
            }

            if ((discovery & (Discovery.WholeAssembly | Discovery.Contract)) != Discovery.None)
            {
                use._scan.ClassesWithContract.UnionWith(ProjectsWithinReach(graph, project.Id));
            }

            if (discovery.HasFlag(Discovery.Reflection))
            {
                use._reflection.ClassesWithContract.UnionWith(ProjectsWithinReach(graph, project.Id));
            }
        }

        return use;
    }

    /// <summary>
    /// The <see cref="UnusedReason" /> explaining how a type in the project could be constructed
    /// without being named, or null when it could not. Away from the call itself, most discoveries
    /// count only for a type with a base type or interface, because that is what such code selects by;
    /// doubting every type within reach would leave nothing reportable in a solution with one such call.
    /// </summary>
    internal string? ReasonFor(INamedTypeSymbol type, ProjectId projectId)
    {
        if (type.TypeKind != TypeKind.Class || type.IsAbstract || type.IsStatic)
        {
            return null;
        }

        var hasContract = HasContract(type);
        if (_scan.Covers(projectId, hasContract))
        {
            return UnusedReason.AssemblyScan;
        }

        return _reflection.Covers(projectId, hasContract) ? UnusedReason.ReflectiveDiscovery : null;
    }

    /// <summary>
    /// The projects whose assemblies a discovery could be given: the ones its project references, and,
    /// because the call may sit in a helper that is handed an assembly, the ones each caller references.
    /// </summary>
    private static HashSet<ProjectId> ProjectsWithinReach(ProjectDependencyGraph graph, ProjectId project)
    {
        var reach = new HashSet<ProjectId>();
        foreach (var caller in graph.GetProjectsThatTransitivelyDependOnThisProject(project).Append(project))
        {
            reach.Add(caller);
            reach.UnionWith(graph.GetProjectsThatThisProjectTransitivelyDependsOn(caller));
        }

        return reach;
    }

    private static bool HasContract(INamedTypeSymbol type) =>
        type.AllInterfaces.Any(contract => !IsEqualityWithItself(contract, type))
        || type.BaseType is { SpecialType: not SpecialType.System_Object };

    /// <summary>The compiler gives every record this interface, and nothing discovers types by it.</summary>
    private static bool IsEqualityWithItself(INamedTypeSymbol contract, INamedTypeSymbol type) =>
        contract is { MetadataName: "IEquatable`1", ContainingNamespace.Name: "System" }
        && SymbolEqualityComparer.Default.Equals(contract.TypeArguments[0], type);

    private static async Task<Discovery> ClassifyAsync(Project project, CancellationToken cancellationToken)
    {
        var found = Discovery.None;
        foreach (var document in project.Documents)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (await document.GetSyntaxRootAsync(cancellationToken) is { } root)
            {
                found = root.DescendantNodes().Aggregate(found, (soFar, node) => soFar | Classify(node));
            }
        }

        return found;
    }

    private static Discovery Classify(SyntaxNode node) =>
        node switch
        {
            InvocationExpressionSyntax invocation when InvokedName(invocation) is { } name => ClassifyCall(name),
            MemberAccessExpressionSyntax access
                when ReflectiveProperties.Contains(access.Name.Identifier.ValueText) => Discovery.Reflection,
            _ => Discovery.None
        };

    private static Discovery ClassifyCall(string name)
    {
        if (WholeAssemblySelectors.Contains(name))
        {
            return Discovery.WholeAssembly;
        }

        if (ContractSelectors.Contains(name))
        {
            return Discovery.Contract;
        }

        return ReflectiveMethods.Contains(name) ? Discovery.Reflection : Discovery.None;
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

    /// <summary>The projects in which a discovery may construct any class, or only one with a contract.</summary>
    private sealed record Reach(HashSet<ProjectId> EveryClass, HashSet<ProjectId> ClassesWithContract)
    {
        internal bool Covers(ProjectId project, bool hasContract) =>
            EveryClass.Contains(project) || (hasContract && ClassesWithContract.Contains(project));
    }

    [Flags]
    private enum Discovery
    {
        None = 0,
        Reflection = 1,
        Contract = 2,
        WholeAssembly = 4
    }
}
