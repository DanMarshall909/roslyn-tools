using System.Text.Json;
using System.Text.RegularExpressions;

using Microsoft.Build.Evaluation;

namespace RoslynTools.Core;

/// <summary>
///     Checks that the last restore still matches a project. A real build restores again when it does
///     not, and can then import other package build files than the ones that were examined.
/// </summary>
internal static partial class RestoreResultAgreement
{
    private const int MinimumVersionParts = 3;
    private const string AllAssets = "runtime;compile;build;native;contentfiles;analyzers;buildtransitive";
    private const string DefaultPrivateAssets = "contentfiles;analyzers;build";

    private static readonly string[] AssetMetadata = ["IncludeAssets", "ExcludeAssets", "PrivateAssets"];

    private static readonly StringComparer PathComparer = OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase
        : StringComparer.Ordinal;

    /// <summary>True when the declared packages and project references are the ones that were restored.</summary>
    internal static bool MatchesDeclarations(Project evaluated, JsonElement restored)
    {
        var restoredProject = restored.GetProperty("project");
        if (FindFramework(restoredProject.GetProperty("frameworks"), evaluated) is not { } framework)
            return false;

        var central = evaluated.GetItems("PackageVersion")
            .GroupBy(item => item.EvaluatedInclude, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(
                group => group.Key,
                group => group.Last().GetMetadataValue("Version"),
                StringComparer.OrdinalIgnoreCase);
        var managedCentrally = IsTrue(evaluated.GetPropertyValue("ManagePackageVersionsCentrally"));
        return (!managedCentrally || SameCentralVersions(framework, central))
               && SamePackages(evaluated, framework, managedCentrally ? central : [])
               && SameProjectReferences(evaluated, restoredProject);
    }

    /// <summary>Lists the build files the restore gave this evaluation, as package and relative path.</summary>
    internal static IEnumerable<(string Package, string File)> ExpectedImports(Project evaluated, JsonElement restored)
    {
        var name = evaluated.GetPropertyValue("TargetFramework");
        var moniker = evaluated.GetPropertyValue("TargetFrameworkMoniker");
        var isOuter = name.Length == 0;
        return restored.GetProperty("targets").EnumerateObject()
            .Where(target => isOuter || Matches(target.Name.Split('/')[0], name, moniker))
            .SelectMany(target => target.Value.EnumerateObject())
            .Where(library => library.Value.TryGetProperty(isOuter ? "buildMultiTargeting" : "build", out _))
            .SelectMany(library => library.Value.GetProperty(isOuter ? "buildMultiTargeting" : "build")
                .EnumerateObject()
                .Where(asset => !asset.Name.EndsWith("/_._", StringComparison.Ordinal))
                .Select(asset => (library.Name, asset.Name)))
            .Distinct();
    }

    private static bool Matches(string candidate, string name, string moniker) =>
        candidate.Equals(name, StringComparison.OrdinalIgnoreCase)
        || candidate.Equals(moniker, StringComparison.OrdinalIgnoreCase);

    private static JsonElement? FindFramework(JsonElement frameworks, Project evaluated)
    {
        var name = evaluated.GetPropertyValue("TargetFramework");
        foreach (var framework in frameworks.EnumerateObject())
        {
            var alias = framework.Value.TryGetProperty("targetAlias", out var value) ? value.GetString() : null;
            if (string.Equals(alias ?? framework.Name, name, StringComparison.OrdinalIgnoreCase))
                return framework.Value;
        }

        return null;
    }

    private static bool SameCentralVersions(JsonElement framework, Dictionary<string, string> central)
    {
        var restored = framework.TryGetProperty("centralPackageVersions", out var versions)
            ? versions.EnumerateObject().ToArray()
            : [];
        return restored.Length == central.Count
               && restored.All(package => central.TryGetValue(package.Name, out var version)
                                          && SameVersion(version, package.Value.GetString()));
    }

    private static bool SamePackages(Project evaluated, JsonElement framework, Dictionary<string, string> central)
    {
        // A restore accepts the same reference twice, with a warning.
        var declared = evaluated.GetItems("PackageReference")
            .DistinctBy(item => (
                item.EvaluatedInclude.ToUpperInvariant(),
                DeclaredVersion(item, central),
                string.Join('|', AssetMetadata.Select(item.GetMetadataValue))))
            .ToArray();
        var restored = framework.TryGetProperty("dependencies", out var dependencies)
            ? dependencies.EnumerateObject().ToDictionary(
                package => package.Name, package => package.Value, StringComparer.OrdinalIgnoreCase)
            : [];
        foreach (var item in declared)
        {
            if (!restored.Remove(item.EvaluatedInclude, out var package)
                || !SameVersion(DeclaredVersion(item, central), Text(package, "version"))
                || !SameAssets(item, package))
                return false;
        }

        // The SDK adds some packages of its own while it restores, after the project is evaluated.
        return restored.Values.All(package =>
            package.TryGetProperty("autoReferenced", out var automatic) && automatic.ValueKind == JsonValueKind.True);
    }

    private static string DeclaredVersion(ProjectItem item, Dictionary<string, string> central)
    {
        var version = item.GetMetadataValue("VersionOverride");
        if (version.Length == 0)
            version = item.GetMetadataValue("Version");
        return version.Length == 0 ? central.GetValueOrDefault(item.EvaluatedInclude, "") : version;
    }

    private static bool SameAssets(ProjectItem item, JsonElement package)
    {
        var declared = Assets(item.GetMetadataValue("IncludeAssets"), AllAssets);
        declared.ExceptWith(Assets(item.GetMetadataValue("ExcludeAssets"), "none"));
        return declared.SetEquals(Assets(Text(package, "include"), AllAssets))
               && Assets(item.GetMetadataValue("PrivateAssets"), DefaultPrivateAssets)
                   .SetEquals(Assets(Text(package, "suppressParent"), DefaultPrivateAssets));
    }

    private static HashSet<string> Assets(string? names, string whenEmpty)
    {
        var assets = Split(string.IsNullOrWhiteSpace(names) ? whenEmpty : names);
        if (assets.Contains("all"))
            return Split(AllAssets);
        assets.Remove("none");
        return assets;
    }

    private static HashSet<string> Split(string names) => names
        .Split([';', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .ToHashSet(StringComparer.OrdinalIgnoreCase);

    private static bool SameProjectReferences(Project evaluated, JsonElement restoredProject)
    {
        var declared = evaluated.GetItems("ProjectReference")
            .Where(item => !item.GetMetadataValue("ReferenceOutputAssembly")
                .Equals("false", StringComparison.OrdinalIgnoreCase))
            // A project file writes a backslash between folders on every operating system, and MSBuild
            // leaves it unless the path exists from where the process started.
            .Select(item => Path.GetFullPath(
                item.EvaluatedInclude.Replace('\\', Path.DirectorySeparatorChar), evaluated.DirectoryPath))
            .ToHashSet(PathComparer);
        var restored = new HashSet<string>(PathComparer);
        if (restoredProject.GetProperty("restore").TryGetProperty("frameworks", out var frameworks)
            && FindFramework(frameworks, evaluated) is { } framework
            && framework.TryGetProperty("projectReferences", out var references))
            restored.UnionWith(references.EnumerateObject().Select(reference => Path.GetFullPath(reference.Name)));
        return declared.SetEquals(restored);
    }

    private static string? Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) ? value.GetString() : null;

    private static bool IsTrue(string value) => value.Equals("true", StringComparison.OrdinalIgnoreCase);

    // NuGet records "1.0" as "[1.0.0, )". Two texts this cannot match count as different.
    private static bool SameVersion(string? declared, string? restored) =>
        Normalize(declared ?? "") == Normalize(restored ?? "");

    private static string Normalize(string range)
    {
        var text = WhitespaceRegex().Replace(range, "").ToLowerInvariant();
        if (text.Length > 0 && text[0] is not ('[' or '('))
            text = $"[{text},)";
        return VersionRegex().Replace(text, match =>
        {
            var parts = match.Groups["numbers"].Value.Split('.')
                .Select(part => part.TrimStart('0') is { Length: > 0 } digits ? digits : "0")
                .ToList();
            while (parts.Count < MinimumVersionParts)
                parts.Add("0");
            if (parts.Count > MinimumVersionParts && parts[^1] == "0")
                parts.RemoveAt(parts.Count - 1);
            return string.Join('.', parts) + match.Groups["label"].Value;
        });
    }

    [GeneratedRegex(@"\s+")]
    private static partial Regex WhitespaceRegex();

    // Floating versions contain an asterisk and are compared as written.
    [GeneratedRegex(@"(?<=[\[(,])(?<numbers>\d+(\.\d+)*)(?<label>-[0-9a-z.-]+)?(\+[0-9a-z.-]+)?(?=[\]),])")]
    private static partial Regex VersionRegex();
}
