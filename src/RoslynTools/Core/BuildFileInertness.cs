using System.Text.RegularExpressions;
using System.Xml.Linq;

using Microsoft.Build.Construction;
using Microsoft.Build.Evaluation;

namespace RoslynTools.Core;

/// <summary>
///     Checks that build files outside the SDK cannot make a real build compile something the
///     design-time load did not see. This is an allow-list: an unknown task, item, property or
///     schedule is a doubt, even when it may be harmless.
/// </summary>
internal sealed partial class BuildFileInertness
{
    private const string GeneratedProgramProperty = "GeneratedProgramFile";

    // The load runs these two SDK targets as well, so analyzers removed after them are gone from both.
    private const string AfterPackageAssets = "ResolvePackageDependenciesForBuild;ResolveNuGetPackageAssets";

    private static readonly HashSet<string> TargetAttributes = Names(
        "Name", "Condition", "BeforeTargets", "AfterTargets", "DependsOnTargets", "Label");

    private static readonly HashSet<string> MessageTasks = Names("Message", "Warning", "Error");

    // Only cleaning, publishing and running tests read these.
    private static readonly HashSet<string> HarmlessItems = Names(
        "FileWrites", "ResolvedFileToPublish", "WasmAssembliesToBundle");

    private static readonly HashSet<string> HarmlessProperties = Names("VSTestTestAdapterPath");

    // These two targets return the source roots of another project.
    private static readonly HashSet<string> SourceRootTargets = Names(
        "InitializeSourceRootMappedPaths", "CoverletGetPathMap", "MsCoverageGetPathMap");

    // They are asked of the project's own references, whose build files are checked as well.
    private const string ReferencedProjects = "@(AnnotatedProjects->'%(FullPath)')";
    private const string ReferencedFramework = "TargetFramework=%(AnnotatedProjects.NearestTargetFramework)";

    private static readonly HashSet<string> SourceRootQueryAttributes = Names(
        "Projects", "Targets", "Properties", "BuildInParallel", "SkipNonexistentTargets", "Condition");

    // The only SDK properties that shipped packages test before they remove an analyzer. A load and a
    // real build give them the same value.
    private static readonly HashSet<string> AnalyzerSwitches = Names(
        "SupportsRoslynComponentVersioning", "EnableConfigurationBindingGenerator");

    // The conditions of the entry point in Microsoft.NET.Test.Sdk 17.8.0 to 18.4.0, and since 18.11.0.
    private static readonly string[] TestEntryPointConditions =
    [
        "'$(GenerateProgramFile)' == 'true'",
        "'$(GenerateProgramFile)' == 'true' AND '$(UseWinUI)' != 'true' AND '$(UseUwpTools)' != 'true'"
    ];

    // What the entry point reads. No other target may touch it.
    private static readonly string[] TestEntryPointInputs =
    [
        "GenerateProgramFile", GeneratedProgramProperty, "UseWinUI", "UseUwpTools",
        "RemoveExistingMicrosoftNETTestSdkProgram", "ProgramCompiles"
    ];

    // The body Microsoft.NET.Test.Sdk uses to add its entry point, which the load runs too.
    private static readonly string TestEntryPointBody = Canonical(XElement.Parse(
        """
        <Target>
          <ItemGroup Condition="'$(Language)' == 'VB' or '$(Language)' == 'C#'">
            <RemoveExistingMicrosoftNETTestSdkProgram Include="@(Compile)" Condition="'%(FileName)' == 'Microsoft.NET.Test.Sdk.Program'" />
            <Compile Remove="@(RemoveExistingMicrosoftNETTestSdkProgram)" />
            <Compile Include="$(GeneratedProgramFile)" />
          </ItemGroup>
          <ItemGroup Condition="'$(Language)' == 'F#'">
            <ProgramCompiles Include="@(Compile)" Condition="'%(Identity)' == 'Program.fs'" />
            <CompileAfter Include="$(GeneratedProgramFile)" Condition="@(ProgramCompiles-&gt;Count()) == 0" />
          </ItemGroup>
          <Warning Condition="@(ProgramCompiles-&gt;Count()) != 0" Text="A 'Program.fs' file can be automatically generated for F# .NET Core test projects. To fix this warning, either delete the file from the project, or set the &lt;GenerateProgramFile&gt; property to 'false'." />
        </Target>
        """).Elements());

    private readonly Project _evaluated;
    private readonly IReadOnlyDictionary<string, XDocument> _files;
    private readonly HashSet<string> _sdkTargets;
    private readonly HashSet<string> _otherTargets;
    private readonly HashSet<string> _assignedInTargets;
    private readonly IReadOnlyCollection<ProjectRootElement> _sdkFiles;
    private readonly Dictionary<string, HashSet<string>> _sdkWords;
    private readonly Dictionary<string, HashSet<string>> _words;

    // sdkWords is filled when first needed and shared between projects, which use the same SDK files.
    internal BuildFileInertness(
        Project evaluated,
        IReadOnlyCollection<ProjectRootElement> sdkFiles,
        IReadOnlyDictionary<string, XDocument> files,
        Dictionary<string, HashSet<string>> sdkWords)
    {
        _evaluated = evaluated;
        _files = files;
        _sdkFiles = sdkFiles;
        _sdkWords = sdkWords;
        _words = files.ToDictionary(file => file.Key, file => Words(file.Value.ToString()));
        _sdkTargets = sdkFiles.SelectMany(file => file.Targets)
            .Select(target => target.Name)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var targets = files.Values.SelectMany(Targets).ToArray();
        _otherTargets = targets.Select(target => Value(target, "Name") ?? "")
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        _assignedInTargets = targets
            .SelectMany(target => target.Descendants())
            .Where(element => element.Parent is { } parent && HasName(parent, "PropertyGroup"))
            .Select(element => element.Name.LocalName)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>Gives the first reason a file is not known to be inert, or null when it is.</summary>
    internal string? FindDoubt(string path)
    {
        var document = _files[path];
        foreach (var element in document.Descendants())
        {
            if (HasName(element, "UsingTask"))
                return "it declares its own build task";
            var texts = element.Attributes().Select(attribute => attribute.Value)
                .Concat(element.HasElements ? [] : [element.Value])
                .Append(element.Name.LocalName)
                .ToArray();
            if (texts.Any(text => text.Contains("StronglyTyped", StringComparison.OrdinalIgnoreCase)))
                return "it generates source from resources";
            if (texts.Any(text => OutsideStateRegex().IsMatch(text)))
                return "it reads files, the registry or the environment while it is evaluated";
            // A target may be skipped at design time, because its whole body is checked below.
            if (!element.AncestorsAndSelf().Any(candidate => HasName(candidate, "Target"))
                && texts.Any(text => DesignTimeRegex().IsMatch(text)))
                return "it behaves differently at design time";
        }

        var ownTargets = Targets(document).Select(target => Value(target, "Name") ?? "")
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (Split(Value(document.Root!, "InitialTargets")).Any(name => !ownTargets.Contains(name)))
            return "it runs another file's target first";

        return Targets(document)
            .Select(target => IsInert(target, document, path)
                ? null
                : $"target '{Value(target, "Name")}' may change what is compiled")
            .FirstOrDefault(doubt => doubt is not null);
    }

    internal static bool HasName(XElement element, string name) =>
        element.Name.LocalName.Equals(name, StringComparison.OrdinalIgnoreCase);

    private bool IsInert(XElement target, XDocument document, string path)
    {
        if (target.Attributes().Any(attribute => !attribute.IsNamespaceDeclaration
                && !TargetAttributes.Contains(attribute.Name.LocalName)))
            return false;

        // A target with an SDK target's name replaces it.
        if (_sdkTargets.Contains(Value(target, "Name") ?? ""))
            return false;

        if (Split(Value(target, "DependsOnTargets")).Any(name =>
                !_otherTargets.Contains(name) && name != "ResolveProjectReferences"))
            return false;

        return IsTestEntryPoint(target, document)
               || target.Elements().All(element => IsInertStep(element, target, document, path));
    }

    private bool IsInertStep(XElement step, XElement target, XDocument document, string path)
    {
        if (HasName(step, "PropertyGroup"))
            return step.Elements().All(property => IsPrivate(property.Name.LocalName, path)
                                                   || HarmlessProperties.Contains(property.Name.LocalName));
        if (HasName(step, "ItemGroup"))
            return step.Elements().All(item => IsPrivate(item.Name.LocalName, path)
                                               || HarmlessItems.Contains(item.Name.LocalName)
                                               || IsAnalyzerRemoval(item, target, document, path));
        if (MessageTasks.Contains(step.Name.LocalName))
            return !step.HasElements;
        if (HasName(step, "Copy"))
            return IsPublishCopy(step, target);
        if (HasName(step, "WriteLinesToFile"))
            return IsOutputFileWrite(step, target);
        return HasName(step, "MSBuild") && IsSourceRootQuery(step, path);
    }

    private bool IsTestEntryPoint(XElement target, XDocument document) =>
        Value(target, "Name") == "GenerateProgramFile"
        && Split(Value(document.Root!, "InitialTargets")).Contains("GenerateProgramFile")
        && target.Attributes().All(attribute => attribute.Name.LocalName is "Name" or "Condition")
        && TestEntryPointConditions.Contains(Value(target, "Condition"))
        && Canonical(target.Elements()) == TestEntryPointBody
        && !_files.Values.SelectMany(Targets)
            .Where(other => other != target)
            .Any(other => Words(other.ToString()).Overlaps(TestEntryPointInputs))
        && File.Exists(_evaluated.GetPropertyValue(GeneratedProgramProperty));

    private bool IsAnalyzerRemoval(XElement item, XElement target, XDocument document, string path) =>
        HasName(item, "Analyzer")
        && !item.HasElements
        && item.Attributes().All(attribute => attribute.Name.LocalName is "Remove" or "Condition")
        && Value(target, "AfterTargets") == AfterPackageAssets
        && Targets(document).All(other => IsSameInEveryBuild(other, path))
        && !document.Descendants().Any(element => DesignTimeRegex().IsMatch(element.Value)
            || element.Attributes().Any(attribute => DesignTimeRegex().IsMatch(attribute.Value)));

    // Every target beside an analyzer removal could feed it, so each must run at the same point with
    // the same result in a load and in a real build.
    private bool IsSameInEveryBuild(XElement target, string path)
    {
        var texts = target.DescendantsAndSelf()
            .SelectMany(element => element.Attributes().Select(attribute => attribute.Value)
                .Concat(element.HasElements ? [] : [element.Value]))
            .ToArray();
        return IsPrivate(Value(target, "Name") ?? "", path)
               && Value(target, "BeforeTargets") is null
               && Value(target, "AfterTargets") is null or AfterPackageAssets
               && target.Elements().All(step => HasName(step, "PropertyGroup")
                                                || HasName(step, "ItemGroup")
                                                || MessageTasks.Contains(step.Name.LocalName))
               && !texts.Any(text => BuildStateRegex().IsMatch(text))
               && texts.SelectMany(text => PropertyNameRegex().Matches(text)).Select(match => match.Groups["name"].Value)
                   .All(name => !_assignedInTargets.Contains(name)
                                && (AnalyzerSwitches.Contains(name) || !IsNamedBySdk(name)))
               && texts.SelectMany(text => ItemNameRegex().Matches(text)).Select(match => match.Groups["name"].Value)
                   .All(name => name == "Analyzer" || IsPrivate(name, path));
    }

    // Publishing happens after compilation.
    private static bool IsPublishCopy(XElement task, XElement target) =>
        !task.HasElements
        && task.Attributes().All(attribute =>
            attribute.Name.LocalName is "SourceFiles" or "DestinationFolder" or "Condition")
        && Value(task, "DestinationFolder")?.StartsWith("$(PublishDir)", StringComparison.Ordinal) == true
        && Value(target, "AfterTargets") == "ComputeFilesToPublish"
        && Value(target, "BeforeTargets") is null;

    // The file name must come from a property set once, in this target, to a plain name in the output folder.
    private bool IsOutputFileWrite(XElement task, XElement target)
    {
        var property = PropertyReferenceRegex().Match(Value(task, "File") ?? "").Groups["name"].Value;
        var assignments = _files.Values.SelectMany(document => document.Descendants())
            .Where(element => HasName(element, property))
            .ToArray();
        return !task.HasElements
               && assignments.Length == 1
               && assignments[0].Parent?.Parent == target
               && OutputFileRegex().IsMatch(assignments[0].Value.Trim());
    }

    private bool IsSourceRootQuery(XElement task, string path)
    {
        var targets = Value(task, "Targets") ?? "";
        return task.Attributes().All(attribute => SourceRootQueryAttributes.Contains(attribute.Name.LocalName))
               && Value(task, "Projects") == ReferencedProjects
               && Value(task, "Properties") == ReferencedFramework
               && SourceRootTargets.Contains(_evaluated.ExpandString(targets).Trim())
               && Words(targets).All(word => !_assignedInTargets.Contains(word))
               && task.Elements().All(output => HasName(output, "Output")
                   && Value(output, "PropertyName") is null
                   && IsPrivate(Value(output, "ItemName") ?? "", path));
    }

    // Private means that no other evaluated file mentions the name, so nothing else can react to it.
    private bool IsPrivate(string name, string path) =>
        name.Length > 0
        && !IsNamedBySdk(name)
        && !_words.Any(file => file.Key != path && file.Value.Contains(name));

    private bool IsNamedBySdk(string name) => _sdkFiles.Any(file => SdkWords(file.FullPath).Contains(name));

    private HashSet<string> SdkWords(string path)
    {
        if (!_sdkWords.TryGetValue(path, out var words))
            _sdkWords[path] = words = Words(File.ReadAllText(path));
        return words;
    }

    private static IEnumerable<XElement> Targets(XDocument document) =>
        document.Descendants().Where(element => HasName(element, "Target"));

    private static string? Value(XElement element, string attribute) => element.Attributes()
        .FirstOrDefault(candidate => candidate.Name.LocalName.Equals(attribute, StringComparison.OrdinalIgnoreCase))
        ?.Value;

    private static string[] Split(string? names) => (names ?? "")
        .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static HashSet<string> Words(string text) => WordRegex().Matches(text)
        .Select(match => match.Value)
        .ToHashSet(StringComparer.OrdinalIgnoreCase);

    private static string Canonical(IEnumerable<XElement> elements) => string.Concat(elements.Select(element =>
        $"<{element.Name.LocalName}"
        + string.Concat(element.Attributes().OrderBy(attribute => attribute.Name.LocalName, StringComparer.Ordinal)
            .Select(attribute => $" {attribute.Name.LocalName}=[{attribute.Value}]"))
        + $">{(element.HasElements ? Canonical(element.Elements()) : element.Value.Trim())}</>"));

    private static HashSet<string> Names(params string[] names) => new(names, StringComparer.OrdinalIgnoreCase);

    // The properties Roslyn's build host sets for a load, the one Visual Studio sets, and the ones
    // that only the command line or a solution build sets. The last group is what the SDK derives from them.
    [GeneratedRegex(
        @"\$\(\s*(DesignTimeBuild|BuildingProject|BuildingInsideVisualStudio|BuildProjectReferences|SkipCompilerExecution|ProvideCommandLineArgs|NonExistentFile|ContinueOnError|ShouldUnsetParentConfigurationAndPlatform|Solution(Dir|Ext|FileName|Name|Path|FilterName)|CurrentSolutionConfigurationContents|BuildingSolutionFile|DOTNET_\w+|EnableSourceLink|GenerateErrorForMissingTargetingPacks|ResolveAssemblyReferences(Silent|Find\w+)|_FindDependencies|_IntellisenseOnlyCompile|_MainReferenceTargetForBuild)\b",
        RegexOptions.IgnoreCase)]
    private static partial Regex DesignTimeRegex();

    [GeneratedRegex(@"\[\s*System\.IO\.(File|Directory)\w*\s*\]|\$\(\s*Registry:|GetRegistryValue|\[\s*System\.Environment\s*\]", RegexOptions.IgnoreCase)]
    private static partial Regex OutsideStateRegex();

    [GeneratedRegex(@"^\$\((?<name>\w+)\)$")]
    private static partial Regex PropertyReferenceRegex();

    [GeneratedRegex(@"^\$\(\[MSBuild\]::EnsureTrailingSlash\('\$\(OutputPath\)'\)\)\.?\w+\$\(AssemblyName\)$")]
    private static partial Regex OutputFileRegex();

    // Files on disk, and property functions other than those on text.
    [GeneratedRegex(@"\bExists\s*\(|\$\(\s*\[(?!System\.String\]::)", RegexOptions.IgnoreCase)]
    private static partial Regex BuildStateRegex();

    [GeneratedRegex(@"\$\(\s*(?<name>\w+)")]
    private static partial Regex PropertyNameRegex();

    [GeneratedRegex(@"@\(\s*(?<name>\w+)|%\(\s*(?<name>\w+)\s*\.")]
    private static partial Regex ItemNameRegex();

    [GeneratedRegex(@"\w+")]
    private static partial Regex WordRegex();
}
