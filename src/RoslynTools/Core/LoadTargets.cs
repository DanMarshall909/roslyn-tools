using System.Text.RegularExpressions;
using System.Xml.Linq;

using Microsoft.Build.Construction;
using Microsoft.Build.Evaluation;
using Microsoft.Build.Execution;

namespace RoslynTools.Core;

/// <summary>
///     Checks that the build steps a workspace load runs give the same result each time, as long as the
///     evaluation and the files recorded here stay the same. Steps of the SDK are trusted. Any other step
///     must be one that only works with values it is given. This is an allow-list: what it does not
///     recognise is a doubt. See docs/adr/0113-reuse-after-evaluating-again.md.
/// </summary>
internal sealed partial class LoadTargets
{
    // Roslyn's build host asks for the first two. The SDK asks a referenced project for the others.
    private static readonly HashSet<string> Roots = Names(
        "Compile", "CoreCompile",
        "GetTargetFrameworks", "GetTargetFrameworksWithPlatformForSingleTargetFramework",
        "GetTargetPath", "GetTargetPathWithTargetPlatformMoniker", "GetNativeManifest",
        "InitializeSourceRootMappedPaths");

    private static readonly HashSet<string> TargetAttributes = Names(
        "Name", "Condition", "BeforeTargets", "AfterTargets", "DependsOnTargets", "Label", "Returns");

    // A load turns these into documents, and a solution with a missing document is not kept. An analyzer
    // is not one of them: a missing one is ignored until it exists.
    private static readonly HashSet<string> LoadedFileItems = Names(
        "AdditionalFiles", "Compile", "EditorConfigFiles", "FileWrites");

    private static readonly HashSet<string> ItemSelections = Names("Include", "Exclude", "Remove");

    // These work out their result from their parameters and, for the first, from a file that is recorded.
    private const string AssemblyIdentityTask = "GetAssemblyIdentity";
    private static readonly HashSet<string> PureTasks = Names(AssemblyIdentityTask, "FindInList");
    private static readonly HashSet<string> MessageTasks = Names("Message", "Warning", "Error");

    private static readonly HashSet<string> PureStaticMembers = Names(
        "MSBuild::EnsureTrailingSlash", "MSBuild::Escape", "MSBuild::IsTargetFrameworkCompatible",
        "MSBuild::ValueOrDefault", "MSBuild::VersionEquals", "MSBuild::VersionNotEquals",
        "MSBuild::VersionGreaterThan", "MSBuild::VersionGreaterThanOrEquals",
        "MSBuild::VersionLessThan", "MSBuild::VersionLessThanOrEquals",
        "System.IO.Path::Combine", "System.IO.Path::GetDirectoryName", "System.IO.Path::GetExtension",
        "System.IO.Path::GetFileName", "System.IO.Path::GetFileNameWithoutExtension",
        "System.String::Concat", "System.String::Copy", "System.String::IsNullOrEmpty",
        "System.String::IsNullOrWhiteSpace", "System.String::Join",
        "System.Version::Parse");

    private static readonly HashSet<string> PureStringMembers = Names(
        "CompareTo", "Contains", "EndsWith", "Equals", "IndexOf", "LastIndexOf", "Replace", "Split",
        "StartsWith", "Substring", "ToLower", "ToLowerInvariant", "ToString", "ToUpper", "ToUpperInvariant",
        "Trim", "TrimEnd", "TrimStart");

    private static readonly HashSet<string> PureItemFunctions = Names(
        "AnyHaveMetadataValue", "ClearMetadata", "Count", "Distinct", "DistinctWithCase", "HasMetadata",
        "Metadata", "Reverse", "WithMetadataValue", "WithoutMetadataValue");

    private readonly Project _evaluated;
    private readonly Func<string, bool> _isSdkFile;
    private readonly Action<string> _recordFile;
    private readonly Lazy<ProjectInstance> _instance;
    private readonly HashSet<string> _assigned = Names();
    private readonly HashSet<string> _usedBySdk = Names();
    private readonly Dictionary<string, XDocument> _documents = new(StringComparer.OrdinalIgnoreCase);

    private LoadTargets(Project evaluated, Func<string, bool> isSdkFile, Action<string> recordFile)
    {
        _evaluated = evaluated;
        _isSdkFile = isSdkFile;
        _recordFile = recordFile;
        _instance = new Lazy<ProjectInstance>(() => evaluated.CreateProjectInstance());
    }

    /// <summary>Gives the first reason to doubt that another load would give the same result, or null.</summary>
    /// <param name="evaluated">The project as the load evaluates it.</param>
    /// <param name="isSdkFile">Tells whether a file belongs to the SDK.</param>
    /// <param name="recordFile">Takes the path of a file whose state a step depends on.</param>
    internal static string? FindDoubt(Project evaluated, Func<string, bool> isSdkFile, Action<string> recordFile)
    {
        var targets = new LoadTargets(evaluated, isSdkFile, recordFile);
        var reached = targets.FindReachedWithLateValues(out var doubt);
        return doubt
               ?? targets.FindTaskDoubt(reached)
               ?? reached.Where(target => !isSdkFile(target.FullPath))
                   .Select(target => targets.IsRepeatable(target) ? null : Describe(target))
                   .FirstOrDefault(found => found is not null);
    }

    private static string Describe(ProjectTargetInstance target) =>
        $"target '{target.Name}' in '{Path.GetFileName(target.FullPath)}' may give another result in the next load";

    // A condition can be decided only when no target that runs changes its values, and which targets run
    // depends on the conditions. So the search is repeated until it finds no further assignment.
    private List<ProjectTargetInstance> FindReachedWithLateValues(out string? doubt)
    {
        var scheduleProperties = Names();
        while (true)
        {
            var reached = FindReached(out doubt);
            var known = _assigned.Count;
            foreach (var target in reached)
                _assigned.UnionWith(AssignedProperties(target));
            if (_assigned.Count > known)
                continue;

            foreach (var target in reached)
            {
                if (_isSdkFile(target.FullPath))
                    ObserveUse(target);
                scheduleProperties.UnionWith(PropertyNames(target.DependsOnTargets));
                scheduleProperties.UnionWith(target.Tasks.Where(IsCallTarget).SelectMany(CalledTargetProperties));
            }

            // What a target runs next must be known from the evaluation.
            doubt ??= reached.Where(target => AssignedProperties(target).Any(scheduleProperties.Contains)
                                              || HasItems(target.DependsOnTargets)
                                              || HasItemsInProperties(target.DependsOnTargets))
                .Select(Describe)
                .FirstOrDefault();
            return reached;
        }
    }

    // The properties and items an SDK step works with, and the items that those properties name in turn.
    private void ObserveUse(ProjectTargetInstance target)
    {
        foreach (var text in Texts(target))
        {
            foreach (var property in PropertyNames(text))
            {
                if (_usedBySdk.Add(PropertyKey(property)))
                    _usedBySdk.UnionWith(ItemNames(_evaluated.GetPropertyValue(property)).Select(ItemKey));
            }

            _usedBySdk.UnionWith(ItemNames(text).Select(ItemKey));
        }
    }

    // An SDK step may look for files with a value that only a target sets, so nothing would record them.
    private bool FeedsSdk(ProjectTargetInstance target) =>
        AssignedProperties(target).Any(name => _usedBySdk.Contains(PropertyKey(name)))
        || AssignedItems(target).Any(name => !LoadedFileItems.Contains(name) && _usedBySdk.Contains(ItemKey(name)));

    // Every target that a load can run. A target whose condition is false still starts the targets before
    // and after it, but not the ones it depends on.
    private List<ProjectTargetInstance> FindReached(out string? doubt)
    {
        doubt = null;
        var hooks = _evaluated.Targets.Values
            .SelectMany(target => SplitExpanded($"{target.BeforeTargets};{target.AfterTargets}")
                .Select(hooked => (hooked, target.Name)))
            .ToLookup(hook => hook.hooked, hook => hook.Name, StringComparer.OrdinalIgnoreCase);
        var initial = _evaluated.Imports.Select(import => import.ImportedProject)
            .Append(_evaluated.Xml)
            .SelectMany(file => SplitExpanded(file.InitialTargets));
        var pending = new Queue<string>(Roots.Concat(initial));
        var seen = Names();
        var reached = new List<ProjectTargetInstance>();
        while (pending.TryDequeue(out var name))
        {
            if (!seen.Add(name))
                continue;
            foreach (var hook in hooks[name])
                pending.Enqueue(hook);
            if (!_evaluated.Targets.TryGetValue(name, out var target) || IsNeverTrue(target.Condition))
                continue;

            reached.Add(target);
            foreach (var dependency in SplitExpanded(target.DependsOnTargets))
                pending.Enqueue(dependency);
            foreach (var task in target.Tasks.Where(task => !IsNeverTrue(task.Condition)))
            {
                if (IsCallTarget(task))
                {
                    if (!IsKnownFromEvaluation(TargetsOf(task)))
                        doubt ??= Describe(target);
                    foreach (var called in SplitExpanded(TargetsOf(task)))
                        pending.Enqueue(called);
                }
                else if (_isSdkFile(target.FullPath) && !IsTrustedSdkTask(task))
                {
                    doubt ??= Describe(target);
                }
            }
        }

        return reached;
    }

    // The SDK runs a command only for a project that asks for it. It asks another project only for the
    // targets that are checked in every project.
    private bool IsTrustedSdkTask(ProjectTaskInstance task) =>
        !Same(task.Name, "Exec")
        && (!Same(task.Name, "MSBuild")
            || (IsKnownFromEvaluation(TargetsOf(task)) && SplitExpanded(TargetsOf(task)).All(Roots.Contains)));

    // A step of the SDK uses the SDK's own code only if nothing registers another task with the same name.
    private string? FindTaskDoubt(IEnumerable<ProjectTargetInstance> reached)
    {
        var trusted = reached.Where(target => _isSdkFile(target.FullPath))
            .SelectMany(target => target.Tasks)
            .Select(task => ShortName(task.Name))
            .Concat(PureTasks)
            .Concat(MessageTasks)
            .Concat(ShippedLoadSteps.BuiltInTasks)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var files = _evaluated.Imports.Select(import => import.ImportedProject).Append(_evaluated.Xml)
            .DistinctBy(file => file.FullPath, StringComparer.OrdinalIgnoreCase);
        foreach (var file in files)
        {
            var isSdk = _isSdkFile(file.FullPath);
            foreach (var registration in file.UsingTasks.Where(task => trusted.Contains(ShortName(task.TaskName))))
            {
                if (!isSdk || (registration.AssemblyFile.Length > 0 && !IsSdkAssembly(registration)))
                    return $"task '{registration.TaskName}' in '{Path.GetFileName(file.FullPath)}' is not the SDK's own";
            }
        }

        return null;
    }

    private bool IsSdkAssembly(ProjectUsingTaskElement registration)
    {
        var file = registration.ContainingProject.FullPath;
        var path = ExpandIn(file, registration.AssemblyFile);
        return path.Length == 0 || _isSdkFile(Path.GetFullPath(
            PackageBuildFiles.WithSystemSeparators(path), Path.GetDirectoryName(file)!));
    }

    private bool IsRepeatable(ProjectTargetInstance target)
    {
        // What these return goes straight to Roslyn or to a project that refers to this one.
        if (Roots.Contains(target.Name) || FindElement(target) is not { } element)
            return false;
        if (ShippedLoadSteps.Find(element) is { } step)
            return IsUndisturbed(step, element, target);

        return !FeedsSdk(target)
               && element.Attributes().All(attribute => attribute.IsNamespaceDeclaration
                                                        || TargetAttributes.Contains(attribute.Name.LocalName))
               && IsPureCondition(element, target)
               && element.Elements().All(child => IsRepeatableStep(child, target));
    }

    // A shipped step may write files and run its own task. Those files must stay where the package puts
    // them, and nothing else may start the step's parts or fill what it reads.
    private bool IsUndisturbed(ShippedLoadStep step, XElement element, ProjectTargetInstance target)
    {
        if (step.CalledTargetProperty is { } called
            && (!Roots.Contains(_evaluated.GetPropertyValue(called)) || IsAssignedElsewhere(called, target)))
            return false;
        var package = step.PackageName(element);
        if (step.PlainNames.Select(name => ShippedLoadStep.NameFor(package, name))
            .Any(name => _evaluated.GetPropertyValue(name).IndexOfAny(['/', '\\', '*', '?', '@', '%']) >= 0
                         || IsAssignedElsewhere(name, target)))
            return false;
        if (step.UnsetNames.Select(name => ShippedLoadStep.NameFor(package, name))
            .Any(name => _evaluated.GetPropertyValue(name).Length > 0 || IsAssignedElsewhere(name, target)))
            return false;

        var folder = Path.GetDirectoryName(target.FullPath)!;
        if (step.Folder is { } watched)
            _recordFile(Path.Combine(folder, watched));
        if (step.TaskAssembly is not { } assembly)
            return true;

        var path = Path.GetFullPath(
            PackageBuildFiles.WithSystemSeparators(ExpandIn(target.FullPath, assembly)), folder);
        _recordFile(path);
        return _evaluated.Imports.Select(import => import.ImportedProject).Append(_evaluated.Xml)
            .SelectMany(file => file.UsingTasks)
            .Where(task => step.Tasks.Contains(ShortName(task.TaskName)))
            .All(task => Same(task.ContainingProject.FullPath, target.FullPath) && task.AssemblyFile == assembly)
               && IsWithinPackage(path, folder);
    }

    private bool IsAssignedElsewhere(string name, ProjectTargetInstance target) => _evaluated.Targets.Values
        .Any(other => !ReferenceEquals(other, target)
                      && AssignedProperties(other).Contains(name, StringComparer.OrdinalIgnoreCase));

    // Build files are one folder below the root of a package, or two when they are for one framework.
    private static bool IsWithinPackage(string path, string buildFolder)
    {
        var root = Path.GetDirectoryName(buildFolder);
        return root is not null
               && path.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    private bool IsRepeatableStep(XElement step, ProjectTargetInstance target)
    {
        if (!IsPureCondition(step, target))
            return false;
        if (HasName(step, "PropertyGroup"))
            return step.Elements().All(property => IsPureCondition(property, target)
                                                   && !property.HasElements
                                                   && IsPureValue(property.Value));
        if (HasName(step, "ItemGroup"))
            return step.Elements().All(item => IsPureItem(item, target));
        if (MessageTasks.Contains(step.Name.LocalName))
            return !step.HasElements && Parameters(step).All(parameter => IsPureText(parameter.Value));
        if (!PureTasks.Contains(step.Name.LocalName)
            || !Parameters(step).All(parameter => IsPureValue(parameter.Value))
            || !step.Elements().All(output => HasName(output, "Output") && !output.HasElements
                                              && IsPureCondition(output, target)))
            return false;
        return !HasName(step, AssemblyIdentityTask)
               || Parameters(step).Where(parameter => Same(parameter.Name.LocalName, "AssemblyFiles"))
                   .All(parameter => TryRecord(parameter.Value, target));
    }

    private bool IsPureItem(XElement item, ProjectTargetInstance target) =>
        IsPureCondition(item, target)
        && Parameters(item).All(attribute => IsPureValue(attribute.Value)
                                             && (!ItemSelections.Contains(attribute.Name.LocalName)
                                                 || IsPlainSelection(attribute.Value)))
        && item.Elements().All(metadata => IsPureCondition(metadata, target)
                                           && !metadata.HasElements
                                           && IsPureValue(metadata.Value));

    // Metadata, and a property that a target sets, can hold a wildcard that the evaluation does not show.
    private bool IsPlainSelection(string text) =>
        !text.Contains("%(", StringComparison.Ordinal) && !PropertyNames(text).Any(_assigned.Contains);

    // A condition may ask whether a file exists, when the evaluation tells which file that is.
    private bool IsPureCondition(XElement element, ProjectTargetInstance target)
    {
        var condition = element.Attributes().FirstOrDefault(attribute => Same(attribute.Name.LocalName, "Condition"));
        if (condition is null)
            return true;
        var files = ExistsRegex().Matches(condition.Value);
        return files.All(match => TryRecord(match.Groups["path"].Value, target))
               && files.Count == AnyExistsRegex().Count(condition.Value)
               && IsPureText(condition.Value)
               && !HasItemsInProperties(condition.Value);
    }

    private bool TryRecord(string path, ProjectTargetInstance target)
    {
        var ownPath = InFile(target.FullPath, path);
        if (!IsKnownFromEvaluation(ownPath) || !IsPureText(ownPath))
            return false;
        foreach (var file in _evaluated.ExpandString(ownPath).Split(';', StringSplitOptions.RemoveEmptyEntries))
            _recordFile(Path.GetFullPath(PackageBuildFiles.WithSystemSeparators(file.Trim()), _evaluated.DirectoryPath));
        return true;
    }

    // A wildcard makes MSBuild search the disk, so none may reach an item.
    private bool IsPureValue(string text) =>
        IsPureText(text)
        && !HasWildcard(text)
        && !AnyExistsRegex().IsMatch(text)
        && !HasItemsInProperties(text)
        && !PropertyNames(text).Any(name => HasWildcard(_evaluated.GetPropertyValue(name)));

    /// <summary>True when a text uses nothing but values, and functions that only work with their arguments.</summary>
    internal static bool IsPureText(string text) =>
        !OutsideStateRegex().IsMatch(text)
        && PropertyStartRegex().Count(text) == ReferenceStartRegex().Count(text)
        && StaticMemberRegex().Matches(text).All(match =>
            PureStaticMembers.Contains($"{match.Groups["type"].Value}::{match.Groups["member"].Value}"))
        && StaticMemberRegex().Count(text) == StaticStartRegex().Count(text)
        && InstanceMemberRegex().Matches(text).All(match => PureStringMembers.Contains(match.Groups["member"].Value))
        && ItemFunctionRegex().Matches(text).All(match => PureItemFunctions.Contains(match.Groups["name"].Value));

    // Only a condition whose values no target can change is decided here. One false part of a list of
    // parts joined by "and" is enough.
    private bool IsNeverTrue(string condition)
    {
        if (string.IsNullOrWhiteSpace(condition))
            return false;
        var parts = OrRegex().IsMatch(condition) || GroupRegex().IsMatch(condition)
            ? [condition]
            : AndRegex().Split(condition);
        return parts.Any(part => IsKnownFromEvaluation(part)
                                 && IsPureText(part)
                                 && !AnyExistsRegex().IsMatch(part)
                                 && !_instance.Value.EvaluateCondition(part));
    }

    private bool IsKnownFromEvaluation(string text) =>
        !HasItems(text)
        && !HasItemsInProperties(text)
        && !PropertyNames(text).Any(name => _assigned.Contains(name)
                                            || Same(name, "MSBuildLastTaskResult")
                                            || name.StartsWith("MSBuildThisFile", StringComparison.OrdinalIgnoreCase));

    private static bool HasItems(string text) =>
        text.Contains("@(", StringComparison.Ordinal) || text.Contains("%(", StringComparison.Ordinal);

    // A property can hold the name of an item list, and only a target that runs reads that list.
    private bool HasItemsInProperties(string text) =>
        PropertyNames(text).Any(name => HasItems(_evaluated.GetPropertyValue(name)));

    private XElement? FindElement(ProjectTargetInstance target)
    {
        if (!_documents.TryGetValue(target.FullPath, out var document))
        {
            using var stream = File.OpenRead(target.FullPath);
            _documents[target.FullPath] = document = XDocument.Load(stream);
        }

        // The last one replaces the others, but only the evaluation knows which conditions were true.
        var found = document.Descendants()
            .Where(element => HasName(element, "Target")
                              && element.Attributes().Any(attribute => Same(attribute.Name.LocalName, "Name")
                                                                       && Same(attribute.Value, target.Name)))
            .Take(2)
            .ToArray();
        return found.Length == 1 ? found[0] : null;
    }

    private string ExpandIn(string file, string text) => _evaluated.ExpandString(InFile(file, text));

    // The name means the folder of the file that uses it, which only the caller knows.
    private static string InFile(string file, string text) => text.Replace(
        "$(MSBuildThisFileDirectory)",
        Path.GetDirectoryName(file) + Path.DirectorySeparatorChar,
        StringComparison.OrdinalIgnoreCase);

    private string[] SplitExpanded(string names) => _evaluated.ExpandString(names)
        .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static IEnumerable<string> AssignedProperties(ProjectTargetInstance target) => target.Children
        .OfType<ProjectPropertyGroupTaskInstance>()
        .SelectMany(group => group.Properties)
        .Select(property => property.Name)
        .Concat(target.Tasks.SelectMany(task => task.Outputs)
            .OfType<ProjectTaskOutputPropertyInstance>()
            .Select(output => output.PropertyName));

    // An item without anything to include or remove changes the metadata of the items that are there.
    private static IEnumerable<string> AssignedItems(ProjectTargetInstance target) => target.Children
        .OfType<ProjectItemGroupTaskInstance>()
        .SelectMany(group => group.Items)
        .Where(item => item.Remove.Length == 0)
        .Select(item => item.ItemType)
        .Concat(target.Tasks.SelectMany(task => task.Outputs)
            .OfType<ProjectTaskOutputItemInstance>()
            .Select(output => output.ItemType));

    private static IEnumerable<string> Texts(ProjectTargetInstance target) =>
        target.Children.SelectMany(child => child switch
        {
            ProjectTaskInstance task => task.Parameters.Values.Append(task.Condition),
            ProjectPropertyGroupTaskInstance group => group.Properties
                .SelectMany(property => new[] { property.Value, property.Condition })
                .Append(group.Condition),
            ProjectItemGroupTaskInstance group => group.Items
                .SelectMany(item => item.Metadata
                    .SelectMany(metadata => new[] { metadata.Value, metadata.Condition })
                    .Concat([item.Include, item.Exclude, item.Remove, item.Condition]))
                .Append(group.Condition),
            _ => []
        }).Concat([target.Condition, target.Inputs, target.Outputs, target.Returns ?? ""]);

    private static string PropertyKey(string name) => $"$({name})";

    private static string ItemKey(string name) => $"@({name})";

    private static IEnumerable<string> ItemNames(string text) => ItemReferenceRegex().Matches(text)
        .Select(match => match.Groups["name"].Value);

    private static bool IsCallTarget(ProjectTaskInstance task) => Same(task.Name, "CallTarget");

    private static string TargetsOf(ProjectTaskInstance task) =>
        task.Parameters.FirstOrDefault(parameter => Same(parameter.Key, "Targets")).Value ?? "";

    private static IEnumerable<string> CalledTargetProperties(ProjectTaskInstance task) => PropertyNames(TargetsOf(task));

    private static IEnumerable<string> PropertyNames(string text) => PropertyReferenceRegex().Matches(text)
        .Select(match => match.Groups["name"].Value);

    private static IEnumerable<XAttribute> Parameters(XElement element) => element.Attributes()
        .Where(attribute => !attribute.IsNamespaceDeclaration && !Same(attribute.Name.LocalName, "Condition"));

    private static string ShortName(string task) => task[(task.LastIndexOf('.') + 1)..];

    private static bool HasWildcard(string text) => text.IndexOfAny(['*', '?']) >= 0;

    private static bool HasName(XElement element, string name) => BuildFileInertness.HasName(element, name);

    private static bool Same(string left, string right) => left.Equals(right, StringComparison.OrdinalIgnoreCase);

    private static HashSet<string> Names(params string[] names) => new(names, StringComparer.OrdinalIgnoreCase);

    [GeneratedRegex(@"\$\(\s*Registry:|\b(ModifiedTime|CreatedTime|AccessedTime|MSBuildStartupDirectory)\b", RegexOptions.IgnoreCase)]
    private static partial Regex OutsideStateRegex();

    [GeneratedRegex(@"\$\(")]
    private static partial Regex PropertyStartRegex();

    // A property, or a static function. Nothing else may follow the opening bracket.
    [GeneratedRegex(@"\$\(\s*(\w+\s*[).\[]|\[)")]
    private static partial Regex ReferenceStartRegex();

    [GeneratedRegex(@"\$\(\s*(?<name>\w+)")]
    private static partial Regex PropertyReferenceRegex();

    // An item list, or the metadata of one item type.
    [GeneratedRegex(@"@\(\s*(?<name>[\w-]+)|%\(\s*(?<name>[\w-]+)\s*\.")]
    private static partial Regex ItemReferenceRegex();

    [GeneratedRegex(@"\[\s*(?<type>[\w.]+)\s*\]\s*::\s*(?<member>\w+)")]
    private static partial Regex StaticMemberRegex();

    [GeneratedRegex(@"::")]
    private static partial Regex StaticStartRegex();

    // A name starts with a letter, so a version number before a bracket in a message is not one.
    [GeneratedRegex(@"\.\s*(?<member>[^\W\d]\w*)\s*\(")]
    private static partial Regex InstanceMemberRegex();

    [GeneratedRegex(@"->\s*(?<name>\w+)\s*\(")]
    private static partial Regex ItemFunctionRegex();

    [GeneratedRegex(@"\bExists\s*\(\s*'(?<path>[^']*)'\s*\)", RegexOptions.IgnoreCase)]
    private static partial Regex ExistsRegex();

    [GeneratedRegex(@"\bExists\s*\(", RegexOptions.IgnoreCase)]
    private static partial Regex AnyExistsRegex();

    [GeneratedRegex(@"\s+and\s+", RegexOptions.IgnoreCase)]
    private static partial Regex AndRegex();

    [GeneratedRegex(@"\bor\b", RegexOptions.IgnoreCase)]
    private static partial Regex OrRegex();

    // A bracket that groups parts, and not one that belongs to a value or a function.
    [GeneratedRegex(@"(^|[\s(!])\(")]
    private static partial Regex GroupRegex();
}
