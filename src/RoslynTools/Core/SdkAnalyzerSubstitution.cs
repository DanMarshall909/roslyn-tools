namespace RoslynTools.Core;

/// <summary>
///     Recognises an analyzer that the .NET SDK supplies when projects were evaluated with one
///     SDK version and loaded with another. Both copies must be the same file, relative to its
///     SDK folder, in the same .NET installation. Analyzers from packages, projects or any other
///     folder never qualify.
/// </summary>
internal sealed record SdkAnalyzerSubstitution(string LoadedIdentity, string Detail)
{
    private const string SdkParentFolder = "sdk";
    private const string SdkContentFolder = "Sdks";

    /// <summary>Every .NET SDK folder has this file. MSBuildLocator relies on it too.</summary>
    private const string SdkMarkerFile = ".version";

    /// <summary>An identity is <c>analyzer:{position}:{path}</c>.</summary>
    private const int IdentityPartCount = 3;

    private static readonly StringComparison PathComparison = OperatingSystem.IsWindows()
        ? StringComparison.OrdinalIgnoreCase
        : StringComparison.Ordinal;

    private sealed record SdkFile(string SdkParent, string Version, string RelativePath);

    /// <summary>
    ///     Finds the loaded copy of an evaluated SDK analyzer. Returns null when there is none, or
    ///     when several could be meant.
    /// </summary>
    internal static SdkAnalyzerSubstitution? Find(string? evaluatedIdentity, IEnumerable<string> loadedIdentities)
    {
        if (ParseSdkFile(evaluatedIdentity) is not { } evaluated)
            return null;

        var candidates = loadedIdentities
            .Select(identity => (Identity: identity, File: ParseSdkFile(identity)))
            .Where(candidate => candidate.File is { } loaded && IsSameFileInAnotherVersion(evaluated, loaded))
            .ToArray();
        if (candidates is not [{ File: { } match } only])
            return null;

        return new SdkAnalyzerSubstitution(
            only.Identity,
            $"Evaluated with .NET SDK {evaluated.Version} but loaded from .NET SDK {match.Version}: '{evaluated.RelativePath}'.");
    }

    private static bool IsSameFileInAnotherVersion(SdkFile evaluated, SdkFile loaded) =>
        string.Equals(evaluated.SdkParent, loaded.SdkParent, PathComparison)
        && string.Equals(evaluated.RelativePath, loaded.RelativePath, PathComparison)
        && !string.Equals(evaluated.Version, loaded.Version, PathComparison);

    private static SdkFile? ParseSdkFile(string? identity)
    {
        if (identity?.Split(':', IdentityPartCount) is not [_, _, var path] || !Path.IsPathFullyQualified(path))
            return null;

        var fullPath = Path.GetFullPath(path);
        for (var folder = Directory.GetParent(fullPath); folder?.Parent is { } parent; folder = parent)
        {
            if (!string.Equals(parent.Name, SdkParentFolder, PathComparison)
                || !File.Exists(Path.Combine(folder.FullName, SdkMarkerFile)))
            {
                continue;
            }

            var relativePath = Path.GetRelativePath(folder.FullName, fullPath);
            return relativePath.StartsWith(SdkContentFolder + Path.DirectorySeparatorChar, PathComparison)
                ? new SdkFile(parent.FullName, folder.Name, relativePath)
                : null;
        }

        return null;
    }
}
