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

    private static readonly HashSet<string> TargetAttributes = Names(
        "Name", "Condition", "BeforeTargets", "AfterTargets", "DependsOnTargets", "Label");

    private static readonly HashSet<string> MessageTasks = Names("Message", "Warning", "Error");

    // Where the SDK puts a file that it copies, relative to the output or publish folder.
    private static readonly HashSet<string> DestinationMetadata = Names(
        "Link", "TargetPath", "RelativePath", "DestinationSubPath", "DestinationSubDirectory");

    // The SDK publishes below one of these. Nothing below them is compiled.
    private static readonly HashSet<string> OutputFolders = Names("bin", "artifacts");

    // The one item of its kind that projects declare. Its targets and properties are checked separately.
    private const string DeclaredReference = "ProjectReference";

    // Not a word, so it cannot be mistaken for a name.
    private const string LateValue = "@()";

    // These two targets return the source roots of another project. They are asked of the project's own
    // references, whose build files are checked as well.
    private static readonly HashSet<string> SourceRootTargets = Names(
        "InitializeSourceRootMappedPaths", "CoverletGetPathMap", "MsCoverageGetPathMap");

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

    private static readonly (string Placeholder, string Group, string Value)[] ShapePlaceholders =
    [
        ("NAME", "name", @"\w+"),
        ("ID", "id", @"[\w.]+"),
        ("SWITCH", "switch", @"Disable\w+SourceGenerator"),
        ("VERSION", "version", @"\d+\.\d+\.\d+")
    ];

    // How System.Text.Json and the Microsoft.Extensions packages collect their analyzers. NAME, ID and
    // SWITCH stand for the package's own names.
    private static readonly Regex AnalyzerGathering = Shape(
        """
        <Target Name="_NAMEGatherAnalyzers">
          <ItemGroup>
            <_NAMEAnalyzer Include="@(Analyzer)" Condition="'%(Analyzer.NuGetPackageId)' == 'ID'" />
          </ItemGroup>
        </Target>
        """);

    // The three ways those packages remove them. The load runs the two SDK targets named here as well,
    // so analyzers removed after them are gone from both.
    private static readonly Regex[] AnalyzerRemovals =
    [
        Shape(
            """
            <Target Name="_NAMEAnalyzerMultiTargeting"
                    Condition="'$(SupportsRoslynComponentVersioning)' != 'true'"
                    AfterTargets="ResolvePackageDependenciesForBuild;ResolveNuGetPackageAssets"
                    DependsOnTargets="_NAMEGatherAnalyzers">
              <ItemGroup>
                <Analyzer Remove="@(_NAMEAnalyzer)"
                          Condition="$([System.String]::Copy('%(_NAMEAnalyzer.Identity)').IndexOf('roslyn4')) &gt;= 0" />
              </ItemGroup>
            </Target>
            """),
        Shape(
            """
            <Target Name="_NAMERemoveAnalyzers"
                    Condition="'$(SWITCH)' == 'true'"
                    AfterTargets="ResolvePackageDependenciesForBuild;ResolveNuGetPackageAssets"
                    DependsOnTargets="_NAMEGatherAnalyzers">
              <ItemGroup>
                <Analyzer Remove="@(_NAMEAnalyzer)" />
              </ItemGroup>
            </Target>
            """),
        Shape(
            """
            <Target Name="_NAME_RemoveAnalyzer"
                    Condition="'$(EnableConfigurationBindingGenerator)' != 'true'"
                    AfterTargets="ResolvePackageDependenciesForBuild;ResolveNuGetPackageAssets">
              <ItemGroup>
                <Analyzer Remove="@(Analyzer-&gt;WithMetadataValue('NuGetPackageId', 'ID'))" />
              </ItemGroup>
            </Target>
            """)
    ];

    private readonly Project _evaluated;
    private readonly IReadOnlyDictionary<string, XDocument> _files;
    private readonly HashSet<string> _sdkTargets;
    private readonly HashSet<string> _otherTargets;
    private readonly HashSet<string> _assignedInTargets;
    private readonly IReadOnlyCollection<ProjectRootElement> _sdkFiles;
    private readonly Dictionary<string, HashSet<string>> _sdkWords;
    private readonly Dictionary<string, HashSet<string>> _words;
    private readonly Dictionary<string, HashSet<string>> _wordsOutsideTargets;
    private readonly Lazy<HashSet<string>> _wordsBesideCoverage;
    private readonly Lazy<HashSet<string>> _wordsInValues;
    private readonly Lazy<HashSet<string>> _scheduleProperties;
    private readonly Lazy<HashSet<string>> _builtItems;
    private readonly Lazy<HashSet<string>> _filesWithEscapingItems;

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
        _wordsOutsideTargets = files.ToDictionary(file => file.Key, file => WordsOutside(file.Value, step => HasName(step, "Target")));
        _wordsBesideCoverage = new Lazy<HashSet<string>>(() => files.Values
            .SelectMany(document => WordsOutside(document, ShippedCoverageSteps.IsStep))
            .ToHashSet(StringComparer.OrdinalIgnoreCase));
        _wordsInValues = new Lazy<HashSet<string>>(WordsInValues);
        _scheduleProperties = new Lazy<HashSet<string>>(FindScheduleProperties);
        _builtItems = new Lazy<HashSet<string>>(FindBuiltItems);
        _filesWithEscapingItems = new Lazy<HashSet<string>>(FindFilesWithEscapingItems);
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
                .Append(OwnText(element))
                .Append(element.Name.LocalName)
                .ToArray();
            if (texts.Any(text => text.Contains("StronglyTyped", StringComparison.OrdinalIgnoreCase)))
                return "it generates source from resources";
            if (texts.Any(text => OutsideStateRegex().IsMatch(text)))
                return "it reads files, the registry or the environment while it is evaluated";
            // A target may be skipped at design time, because its whole body is checked below.
            if (!element.AncestorsAndSelf().Any(candidate => HasName(candidate, "Target"))
                && texts.Any(text => BuildProcessRegex().IsMatch(text) || BuildOutputRegex().IsMatch(text)))
                return "it depends on the build process or on an earlier build";
            if (element.Parent is { } parent && HasName(parent, "PropertyGroup")
                && _scheduleProperties.Value.Contains(element.Name.LocalName))
                return "it changes which targets a build runs";
            if (element.Parent is { } group && (HasName(group, "ItemGroup") || HasName(group, "ItemDefinitionGroup"))
                && _builtItems.Value.Contains(element.Name.LocalName))
                return "it changes which projects a build runs";
            if (IsPropertyOrMetadata(element) && ContainsMarkup(element))
                return "it sets a value that contains markup";
        }

        if (_filesWithEscapingItems.Value.Contains(path))
            return "it copies a file to a place outside the output folder";

        var ownTargets = Targets(document).Select(target => Value(target, "Name") ?? "")
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (Split(Value(document.Root!, "InitialTargets")).Any(name => !ownTargets.Contains(name)))
            return "it runs another file's target first";
        if (Split(Value(document.Root!, "DefaultTargets")).Any(name => !Same(name, "Build")))
            return "it changes which target a build runs";

        return Targets(document)
            .Where(target => !IsInert(target, document, path))
            .Select(DescribeTarget)
            .FirstOrDefault();
    }

    internal static bool HasName(XElement element, string name) =>
        element.Name.LocalName.Equals(name, StringComparison.OrdinalIgnoreCase);

    private bool IsInert(XElement target, XDocument document, string path)
    {
        if (target.Attributes().Any(attribute => !attribute.IsNamespaceDeclaration
                && !TargetAttributes.Contains(attribute.Name.LocalName)))
            return false;

        // A target with an SDK target's name replaces it, and MSBuild also accepts the name escaped.
        var name = Value(target, "Name") ?? "";
        if (name.Contains('%') || _sdkTargets.Contains(name))
            return false;

        if (ShippedCoverageSteps.IsTarget(target))
            return IsUndisturbedCoverageStep(target);

        // The targets of these files are all checked. Any other target could change files.
        if (Split(Value(target, "DependsOnTargets")).Any(dependency => !_otherTargets.Contains(dependency)))
            return false;

        return IsTestEntryPoint(target, document)
               || IsShippedAnalyzerRemoval(target, document, path)
               || target.Elements().All(element => IsInertStep(element, path));
    }

    // An unknown target may only show messages and set what nothing else reads.
    private bool IsInertStep(XElement step, string path)
    {
        if (HasName(step, "PropertyGroup"))
            return step.Elements().All(property => IsPrivate(property.Name.LocalName, path));
        if (HasName(step, "ItemGroup"))
            return step.Elements().All(item => IsPrivate(item.Name.LocalName, path));
        return IsMessage(step);
    }

    internal static bool IsMessage(XElement step) =>
        MessageTasks.Contains(step.Name.LocalName) && !step.HasElements;

    /// <summary>
    ///     Gives the first target in a file of the project itself that does more than show messages and
    ///     set what nothing else reads. A real build runs targets that a load skips.
    /// </summary>
    internal string? FindTargetDoubt(string path) => Targets(_files[path])
        .Where(target => ReplacesSdkTarget(Value(target, "Name") ?? "")
                         || !target.Elements().All(step => IsInertStep(step, path)))
        .Select(DescribeTarget)
        .FirstOrDefault();

    // The SDK has empty targets, such as BeforeBuild, for a project to fill.
    private bool ReplacesSdkTarget(string name) => _sdkFiles.SelectMany(file => file.Targets)
        .Any(target => Same(target.Name, name) && target.Count > 0);

    private static string DescribeTarget(XElement target) =>
        $"target '{Value(target, "Name")}' may change what is compiled";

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

    private bool IsShippedAnalyzerRemoval(XElement target, XDocument document, string path)
    {
        var removal = AnalyzerRemovals.Select(shape => shape.Match(Canonical([target])))
            .FirstOrDefault(match => match.Success);
        if (removal is null)
            return false;

        // Nothing but the package's own shipped targets may mention the names they use.
        var package = removal.Groups["name"].Value;
        var rest = new XElement(document.Root!);
        foreach (var shipped in rest.Descendants().Where(element => IsShippedFor(package, element)).ToArray())
            shipped.Remove();
        var restWords = Words(rest.ToString());
        string[] names = [Value(target, "Name")!, $"_{package}GatherAnalyzers", $"_{package}Analyzer"];
        return names.All(name => IsPrivate(name, path) && !restWords.Contains(name))
               && !Words(Value(target, "Condition")!).Overlaps(_assignedInTargets);
    }

    private static bool IsShippedFor(string package, XElement element) =>
        HasName(element, "Target")
        && AnalyzerRemovals.Append(AnalyzerGathering)
            .Any(shape => shape.Match(Canonical([element])).Groups["name"].Value == package);

    // Nothing but the shipped steps may mention the names they use, start them or fill what they read.
    private bool IsUndisturbedCoverageStep(XElement target)
    {
        if (ShippedCoverageSteps.SourceRootTarget(target) is { } sourceRootTarget
            && !SourceRootTargets.Contains(_evaluated.ExpandString(sourceRootTarget)))
            return false;

        if (ShippedCoverageSteps.RunsAfterPublish(target) && !PublishesToOutputFolder())
            return false;

        var reserved = ShippedCoverageSteps.ReservedNames(target).ToArray();
        var untouched = reserved.Concat(ShippedCoverageSteps.RequiredSdkNames(target)).ToArray();
        return !_sdkFiles.Any(file => SdkWords(file.FullPath).Overlaps(reserved))
               && !_wordsBesideCoverage.Value.Overlaps(untouched)
               && !untouched.Any(IsInValue);
    }

    // Many properties decide the publish folder, so its final value is checked.
    private bool PublishesToOutputFolder()
    {
        var folder = Path.GetFullPath(_evaluated.GetPropertyValue("PublishDir"), _evaluated.DirectoryPath);
        return FolderNames(Path.GetRelativePath(_evaluated.DirectoryPath, folder)).Any(OutputFolders.Contains);
    }

    private HashSet<string> FindFilesWithEscapingItems() => _evaluated.Items.SelectMany(item => item.Metadata)
        .Concat(_evaluated.AllEvaluatedItemDefinitionMetadata)
        .Where(metadata => DestinationMetadata.Contains(metadata.Name)
                           && IsFromCheckedFile(metadata.Xml)
                           && LeavesFolder(metadata.EvaluatedValue))
        .Select(metadata => Path.GetFullPath(metadata.Xml.ContainingProject.FullPath))
        .ToHashSet(StringComparer.OrdinalIgnoreCase);

    private static bool LeavesFolder(string path) =>
        Path.IsPathRooted(path) || FolderNames(path).Contains("..");

    private static string[] FolderNames(string path) =>
        path.Split(['/', '\\'], StringSplitOptions.TrimEntries);

    // The items the SDK gives to its MSBuild tasks, and the items it makes them from.
    private HashSet<string> FindBuiltItems()
    {
        var targets = _sdkFiles.SelectMany(file => file.Targets).ToArray();
        var includes = targets.SelectMany(target => target.ItemGroups).SelectMany(group => group.Items)
            .ToLookup(item => item.ItemType, item => item.Include, StringComparer.OrdinalIgnoreCase);
        var found = FollowReferences(
            targets.SelectMany(target => target.Tasks).Where(task => task.Name == "MSBuild")
                .Select(task => task.GetParameter("Projects")),
            ItemReferenceRegex(),
            includes);
        found.Remove(DeclaredReference);
        return found;
    }

    private static HashSet<string> WordsOutside(XDocument document, Func<XElement, bool> isLeftOut)
    {
        var copy = new XDocument(document);
        foreach (var element in copy.Root!.Descendants().Where(isLeftOut).ToArray())
            element.Remove();
        return Words(copy.ToString());
    }

    // The SDK reads some names from properties and items, such as CompilerVisibleProperty. A value can
    // spell a name escaped or in parts, which a search of the file would miss.
    private bool IsInValue(string name) =>
        _wordsInValues.Value.Contains(name) || _wordsInValues.Value.Contains(LateValue);

    private HashSet<string> WordsInValues()
    {
        var properties = _evaluated.AllEvaluatedProperties
            .Where(property => IsFromCheckedFile(property.Xml))
            .Select(property => property.EvaluatedValue)
            .ToArray();
        var includes = _evaluated.Items.Where(item => IsFromCheckedFile(item.Xml)).Select(item => item.EvaluatedInclude);
        var metadata = _evaluated.Items.SelectMany(item => item.Metadata)
            .Concat(_evaluated.AllEvaluatedItemDefinitionMetadata)
            .Where(value => IsFromCheckedFile(value.Xml))
            .Select(value => value.EvaluatedValue);
        var words = properties.Concat(includes).Concat(metadata).SelectMany(Words)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        // Items in a property are expanded only when a target uses it, so they could give any name.
        if (properties.Any(value => value.Contains("@(", StringComparison.Ordinal)
                                    || value.Contains("%(", StringComparison.Ordinal)))
            words.Add(LateValue);
        return words;
    }

    private bool IsFromCheckedFile(ProjectElement? element) =>
        element is not null && _files.ContainsKey(Path.GetFullPath(element.ContainingProject.FullPath));

    // The properties the SDK uses to decide which targets run, and the ones their values come from.
    private HashSet<string> FindScheduleProperties()
    {
        var values = _sdkFiles.SelectMany(file => file.Properties)
            .ToLookup(property => property.Name, property => property.Value, StringComparer.OrdinalIgnoreCase);
        return FollowReferences(
            _sdkFiles.SelectMany(file => file.Targets).SelectMany(ScheduleTexts),
            PropertyReferenceRegex(),
            values);
    }

    private static HashSet<string> FollowReferences(
        IEnumerable<string> texts, Regex reference, ILookup<string, string> values)
    {
        var found = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var pending = new Queue<string>(texts);
        while (pending.TryDequeue(out var text))
        {
            foreach (Match match in reference.Matches(text))
            {
                var name = match.Groups["name"].Value;
                if (!found.Add(name))
                    continue;
                foreach (var value in values[name])
                    pending.Enqueue(value);
            }
        }

        return found;
    }

    private static IEnumerable<string> ScheduleTexts(ProjectTargetElement target) =>
        target.Tasks.Where(task => task.Name is "CallTarget" or "MSBuild").Select(task => task.GetParameter("Targets"))
            .Concat([target.DependsOnTargets, target.BeforeTargets, target.AfterTargets]);

    // Private means that nothing outside the targets of its own file mentions the name, so nothing else
    // can react to it. The targets are all checked.
    // The word search would miss a name that contains a hyphen, so such a name is never private.
    private bool IsPrivate(string name, string path) =>
        PlainNameRegex().IsMatch(name)
        && !_sdkFiles.Any(file => SdkWords(file.FullPath).Contains(name))
        && !_words.Any(file => file.Key != path && file.Value.Contains(name))
        && !_wordsOutsideTargets[path].Contains(name)
        && !IsInValue(name);

    private HashSet<string> SdkWords(string path)
    {
        if (!_sdkWords.TryGetValue(path, out var words))
            _sdkWords[path] = words = Words(File.ReadAllText(path));
        return words;
    }

    private static IEnumerable<XElement> Targets(XDocument document) =>
        document.Descendants().Where(element => HasName(element, "Target"));

    private static bool IsPropertyOrMetadata(XElement element) =>
        element.Parent is { } parent
        && (HasName(parent, "PropertyGroup")
            || (parent.Parent is { } group && (HasName(group, "ItemGroup") || HasName(group, "ItemDefinitionGroup"))));

    // MSBuild drops comments from a value, but not when the value contains other markup.
    private static bool ContainsMarkup(XElement value) =>
        value.Nodes().Any(node => node is XElement or XProcessingInstruction)
        || (value.Nodes().Any(node => node is XCData) && value.Nodes().Any(node => node is XComment));

    // MSBuild keeps text beside a child element as part of a property's value.
    private static string OwnText(XElement element) =>
        string.Concat(element.Nodes().OfType<XText>().Select(text => text.Value));

    private static string? Value(XElement element, string attribute) => element.Attributes()
        .FirstOrDefault(candidate => candidate.Name.LocalName.Equals(attribute, StringComparison.OrdinalIgnoreCase))
        ?.Value;

    private static string[] Split(string? names) => (names ?? "")
        .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static HashSet<string> Words(string text) => WordRegex().Matches(text)
        .Select(match => match.Value)
        .ToHashSet(StringComparer.OrdinalIgnoreCase);

    private static bool Same(string left, string right) => left.Equals(right, StringComparison.OrdinalIgnoreCase);

    internal static string Canonical(IEnumerable<XElement> elements) => string.Concat(elements.Select(element =>
        $"<{element.Name.LocalName}"
        + string.Concat(element.Attributes().OrderBy(attribute => attribute.Name.LocalName, StringComparer.Ordinal)
            .Select(attribute => $" {attribute.Name.LocalName}=[{attribute.Value.Replace("]", "]]", StringComparison.Ordinal)}]"))
        + $">{(element.HasElements ? Canonical(element.Elements()) : element.Value.Trim())}</>"));

    // Matches the canonical form of a target, where each placeholder has one value throughout.
    internal static Regex Shape(string target)
    {
        var pattern = Regex.Escape(Canonical([XElement.Parse(target)]));
        foreach (var (placeholder, group, value) in ShapePlaceholders)
        {
            var occurrence = new Regex(placeholder);
            pattern = occurrence.Replace(pattern, $"(?<{group}>{value})", 1);
            pattern = occurrence.Replace(pattern, $@"\k<{group}>");
        }

        return new Regex($"^{pattern}$", RegexOptions.CultureInvariant);
    }

    private static HashSet<string> Names(params string[] names) => new(names, StringComparer.OrdinalIgnoreCase);

    // The properties that describe the build process, and the one that only Visual Studio sets. The
    // comparison of a load with a real build finds a use of any other property that differs.
    [GeneratedRegex(
        @"\$\(\s*(BuildingInsideVisualStudio|DOTNET_\w+|MSBUILD_\w+|MSBuild(NodeCount|StartupDirectory))\b",
        RegexOptions.IgnoreCase)]
    private static partial Regex BuildProcessRegex();

    // What an earlier build left behind, which a clean build does not see.
    [GeneratedRegex(
        @"\bExists\s*\(.*\$\(\s*(OutputPath|OutDir|TargetDir|TargetPath|BaseOutputPath|BaseIntermediateOutputPath|IntermediateOutputPath)\b",
        RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex BuildOutputRegex();

    [GeneratedRegex(@"\[\s*System\.IO\.(File|Directory)\w*\s*\]|\$\(\s*Registry:|GetRegistryValue|\[\s*System\.Environment\s*\]", RegexOptions.IgnoreCase)]
    private static partial Regex OutsideStateRegex();

    [GeneratedRegex(@"\$\(\s*(?<name>\w+)")]
    private static partial Regex PropertyReferenceRegex();

    [GeneratedRegex(@"[@%]\(\s*(?<name>\w+)")]
    private static partial Regex ItemReferenceRegex();

    [GeneratedRegex(@"^\w+$")]
    private static partial Regex PlainNameRegex();

    [GeneratedRegex(@"\w+")]
    private static partial Regex WordRegex();
}
