using Microsoft.Build.Construction;
using Microsoft.Build.Evaluation;

namespace RoslynTools.Core;

/// <summary>
///     Compares how a real build evaluates a project with how a load does. What the SDK itself does
///     differently for a load is expected, so only differences that come from other files count.
/// </summary>
internal static class EvaluationComparison
{
    /// <summary>Lists the files that give a real build something else, each with the first difference.</summary>
    internal static IEnumerable<(string Path, string Reason)> Differences(
        Project real, Project loaded, Func<string, bool> isSdkFile)
    {
        foreach (var (property, value) in Changed(Assignments(real, isSdkFile), Assignments(loaded, isSdkFile)))
        {
            if (!IsPassed(real, property.Name, value) && !IsPassed(loaded, property.Name, value))
                yield return (FileOf(property), $"a real build gives '{property.Name}' another value");
        }

        foreach (var (metadata, _) in Changed(Defaults(real, isSdkFile), Defaults(loaded, isSdkFile)))
            yield return (FileOf(metadata),
                $"a real build gives the items '{((ProjectItemDefinitionElement)metadata.Parent).ItemType}' other metadata");

        foreach (var (importer, path) in Changed(Imports(real, isSdkFile), Imports(loaded, isSdkFile)))
            yield return (
                isSdkFile(importer) ? path : importer,
                $"only one of a real build and a load imports '{Path.GetFileName(path)}'");

        foreach (var itemType in real.ItemTypes.Union(loaded.ItemTypes, StringComparer.OrdinalIgnoreCase))
        {
            if (FirstChange([.. real.GetItems(itemType)], [.. loaded.GetItems(itemType)]) is not { } item)
                continue;

            var file = FileOf(item.Xml);
            yield return (
                isSdkFile(file) ? Path.GetFullPath(real.FullPath) : file,
                $"a real build has other '{itemType}' items");
        }
    }

    // One evaluation can set a default that the other was given from outside. The value is then the same.
    private static bool IsPassed(Project project, string name, string value) =>
        project.GlobalProperties.TryGetValue(name, out var passed)
        && passed.Equals(value, StringComparison.OrdinalIgnoreCase);

    // Both evaluations share the parsed files, so the same element is the same object in both.
    private static HashSet<T> Changed<T>(HashSet<T> real, HashSet<T> loaded)
    {
        real.SymmetricExceptWith(loaded);
        return real;
    }

    private static HashSet<(ProjectPropertyElement, string)> Assignments(Project project, Func<string, bool> isSdkFile) =>
        project.AllEvaluatedProperties
            .Where(property => property.Xml is not null && !isSdkFile(FileOf(property.Xml)))
            .Select(property => (property.Xml, property.EvaluatedValue))
            .ToHashSet();

    private static HashSet<(ProjectMetadataElement, string)> Defaults(Project project, Func<string, bool> isSdkFile) =>
        project.AllEvaluatedItemDefinitionMetadata
            .Where(metadata => metadata.Xml is not null && !isSdkFile(FileOf(metadata.Xml)))
            .Select(metadata => (metadata.Xml, metadata.EvaluatedValue))
            .ToHashSet();

    // Named by file, because MSBuild makes a new element for each import that an SDK reference implies.
    private static HashSet<(string Importer, string Path)> Imports(Project project, Func<string, bool> isSdkFile) =>
        project.Imports
            .Select(import => (Importer: FileOf(import.ImportingElement), Path: Path.GetFullPath(import.ImportedProject.FullPath)))
            .Where(import => !isSdkFile(import.Path) || !isSdkFile(import.Importer))
            .ToHashSet();

    private static ProjectItem? FirstChange(ProjectItem[] real, ProjectItem[] loaded)
    {
        var shared = Math.Min(real.Length, loaded.Length);
        for (var index = 0; index < shared; index++)
        {
            if (Describe(real[index]) != Describe(loaded[index]))
                return real[index];
        }

        return real.Length == loaded.Length ? null : (real.Length > loaded.Length ? real : loaded)[shared];
    }

    private static string Describe(ProjectItem item) => item.EvaluatedInclude + string.Concat(item.DirectMetadata
        .OrderBy(metadata => metadata.Name, StringComparer.OrdinalIgnoreCase)
        .Select(metadata => $"|{metadata.Name}={metadata.EvaluatedValue}"));

    private static string FileOf(ProjectElement element) => Path.GetFullPath(element.ContainingProject.FullPath);
}
