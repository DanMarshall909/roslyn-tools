using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Xml;

using Microsoft.Build.Evaluation;
using Microsoft.Build.Exceptions;

namespace RoslynTools.Core;

/// <summary>What another load of a workspace would start from.</summary>
/// <param name="Value">Two equal values mean that a load would give the same projects. Null when there is a doubt.</param>
/// <param name="Doubt">Why another load could still differ, or null.</param>
internal sealed record WorkspaceEvaluation(string? Value, string? Doubt);

/// <summary>Works out the projects of a workspace again without building or loading them.</summary>
internal interface IWorkspaceEvaluationEvidence
{
    Task<WorkspaceEvaluation> CollectAsync(string solutionPath, CancellationToken cancellationToken);
}

/// <summary>
///     Evaluates every project that a load reaches, in each target framework, with the properties of a load.
///     The result covers every evaluated value and the state of every file those values name, and is a doubt
///     when a load runs a step that could use anything else.
///     See docs/adr/0113-reuse-after-evaluating-again.md.
/// </summary>
internal sealed class WorkspaceEvaluationEvidence : IWorkspaceEvaluationEvidence
{
    private const string Missing = "missing";

    private static readonly StringComparer PathComparer = OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase
        : StringComparer.Ordinal;

    // The languages that a workspace load opens.
    private static readonly string[] LoadedProjectExtensions = [".csproj", ".vbproj"];

    // These make the compiler or the reference search read files that the evaluation does not name.
    private static readonly string[] OpaqueProperties =
    [
        "AdditionalLibPaths", "AllowedReferenceAssemblyFileExtensions", "AssemblyOriginatorKeyFile",
        "AssemblySearchPaths", "CodeAnalysisRuleSet", "CodeAnalysisRuleSetDirectories", "CompilerResponseFile",
        "CryptoKeyContainer", "CryptoKeyFile", "DelaySign", "DesignTimeAssemblySearchPaths", "KeyContainerName",
        "KeyOriginatorFile", "PublicSign", "ReferencePath", "ResolvedCodeAnalysisRuleSet", "SignAssembly"
    ];

    private static readonly string[] OutputFolderProperties = ["OutDir", "IntermediateOutputPath"];

    // The registry and the global assembly cache decide what these mean.
    private static readonly string[] MachineItems = ["COMReference", "COMFileReference", "NativeReference"];

    private static readonly string[] AssemblyExtensions = [".dll", ".exe", ".winmd"];

    async Task<WorkspaceEvaluation> IWorkspaceEvaluationEvidence.CollectAsync(
        string solutionPath, CancellationToken cancellationToken)
    {
        try
        {
            return await CollectAsync(solutionPath, cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // Without evidence the solution is loaded again. That load reports a fault that matters.
            return new WorkspaceEvaluation(null, $"the evaluation failed: {exception.GetBaseException().Message}");
        }
    }

    /// <summary>Evaluates the workspace now. Collect it before and after a load to know what the load saw.</summary>
    /// <param name="solutionPath">The solution that a load would open.</param>
    /// <param name="cancellationToken">Stops the work.</param>
    internal static async Task<WorkspaceEvaluation> CollectAsync(
        string solutionPath, CancellationToken cancellationToken)
    {
        var workspaceProperties = await LoadProperties.ReadForWorkspaceAsync(solutionPath, cancellationToken);
        var solutionBuild = await SolutionBuild.ReadAsync(
            solutionPath,
            workspaceProperties["Configuration"],
            Environment.GetEnvironmentVariable("Platform"),
            cancellationToken);
        var seed = await WorkspaceManifestDiscovery.SeedAsync(solutionPath, cancellationToken);
        if (seed.Diagnostics.Any(diagnostic => diagnostic.Impact != CompletenessDiagnosticImpact.None))
            return new WorkspaceEvaluation(null, "the solution could not be read completely");

        var projects = seed.Manifest.Inputs
            .Where(input => input.Kind == SemanticInputKind.Project)
            .Select(input => Path.GetFullPath(input.ProjectPath ?? input.Path ?? input.Id));
        return await new Collection(
                LoadProperties.Create(workspaceProperties, solutionPath),
                project => solutionBuild.PropertiesFor(project, workspaceProperties))
            .RunAsync(solutionPath, projects, cancellationToken);
    }

    private sealed class Collection(
        Dictionary<string, string> loadProperties,
        Func<string, Dictionary<string, string>> readBuildProperties)
    {
        private readonly List<string> _values = [];
        private readonly List<string> _references = [];
        private readonly HashSet<string> _contents = new(PathComparer);
        private readonly HashSet<string> _listedFolders = new(PathComparer);
        private readonly HashSet<string> _presences = new(PathComparer);
        private readonly HashSet<string> _restoreResults = new(PathComparer);
        private readonly HashSet<string> _packages = new(PathComparer);
        private string? _doubt;

        internal async Task<WorkspaceEvaluation> RunAsync(
            string solutionPath, IEnumerable<string> projects, CancellationToken cancellationToken)
        {
            _contents.UnionWith(RealBuildSettings.ListSolutionBuildCandidates(solutionPath));
            var seen = new HashSet<string>(PathComparer);
            var next = projects.Where(seen.Add).ToArray();
            while (_doubt is null && next.Length > 0)
            {
                // The projects do not affect each other. Their results are joined in a fixed order.
                var observed = new Collection[next.Length];
                Parallel.For(
                    0,
                    next.Length,
                    new ParallelOptions
                    {
                        CancellationToken = cancellationToken,
                        MaxDegreeOfParallelism = Environment.ProcessorCount
                    },
                    index => observed[index] = ObserveProject(next[index]));
                foreach (var project in observed)
                    Join(project);
                next = observed.SelectMany(project => project._references).Where(seen.Add).ToArray();
            }

            return _doubt is null
                ? new WorkspaceEvaluation(await HashAsync(cancellationToken), null)
                : new WorkspaceEvaluation(null, _doubt);
        }

        private void Join(Collection project)
        {
            _values.AddRange(project._values);
            _contents.UnionWith(project._contents);
            _listedFolders.UnionWith(project._listedFolders);
            _presences.UnionWith(project._presences);
            _doubt ??= project._doubt;
        }

        private Collection ObserveProject(string path)
        {
            var project = new Collection(loadProperties, readBuildProperties);
            project._contents.Add(path);
            if (!File.Exists(path) || !LoadedProjectExtensions.Contains(Path.GetExtension(path), PathComparer))
                return project;

            try
            {
                project.Evaluate(path);
            }
            catch (Exception exception) when (exception is InvalidProjectFileException
                                                   or IOException
                                                   or UnauthorizedAccessException
                                                   or XmlException
                                                   or ArgumentException
                                                   or InvalidOperationException)
            {
                project._doubt = $"project '{Path.GetFileName(path)}' could not be evaluated";
            }

            return project;
        }

        private void Evaluate(string path)
        {
            using var collection = new ProjectCollection();
            _contents.UnionWith(RealBuildSettings.ListResponseFileCandidates(Path.GetDirectoryName(path)!));
            foreach (var project in EvaluateContexts(collection, path, loadProperties))
                Observe(project, isLoad: true);
            // Whether the load is complete was decided by comparing it with a real build.
            foreach (var project in EvaluateContexts(collection, path, readBuildProperties(path)))
                Observe(project, isLoad: false);
        }

        private static IEnumerable<Project> EvaluateContexts(
            ProjectCollection collection, string path, Dictionary<string, string> properties)
        {
            var outer = collection.LoadProject(path, properties, null);
            yield return outer;
            if (outer.GetPropertyValue("TargetFramework").Length > 0)
                yield break;

            foreach (var framework in Split(outer.GetPropertyValue("TargetFrameworks"))
                         .Distinct(StringComparer.OrdinalIgnoreCase))
            {
                yield return collection.LoadProject(
                    path,
                    new Dictionary<string, string>(properties, StringComparer.OrdinalIgnoreCase)
                    {
                        ["TargetFramework"] = framework
                    },
                    null);
            }
        }

        private void Observe(Project project, bool isLoad)
        {
            var sdkRoot = PackageBuildFiles.FindSdkRoot(project);
            var addedToSdk = PackageBuildFiles.FindAddedToSdk(project.Imports.Select(import =>
                (import.ImportingElement.ContainingProject.FullPath, import.ImportedProject.FullPath)));
            var sdkFiles = new Dictionary<string, bool>(PathComparer);
            // The SDK's folder can also hold packages that a restore added, and those are not the SDK's own.
            bool IsSdkFile(string file) => sdkFiles.TryGetValue(file, out var known)
                ? known
                : sdkFiles[file] = !PathComparer.Equals(file, project.FullPath)
                                   && PackageBuildFiles.IsWithin(Path.GetFullPath(file), sdkRoot)
                                   && !addedToSdk.Contains(file)
                                   && !IsInPackage(file);

            ObserveRestore(project);
            ObserveGit(project.DirectoryPath);

            _values.Add($"project {project.FullPath}");
            foreach (var property in project.Properties.OrderBy(property => property.Name, StringComparer.Ordinal))
                _values.Add($"{property.Name}={property.EvaluatedValue}");
            foreach (var import in project.Imports.Select(import => import.ImportedProject.FullPath))
            {
                _values.Add($"import {import}");
                if (!IsSdkFile(import))
                    _contents.Add(Path.GetFullPath(import));
            }

            foreach (var item in project.Items)
            {
                _values.Add($"item {item.ItemType} {item.EvaluatedInclude}");
                foreach (var metadata in item.Metadata.OrderBy(metadata => metadata.Name, StringComparer.Ordinal))
                    _values.Add($"{metadata.Name}={metadata.EvaluatedValue}");
                ObserveItemFile(project, item, IsSdkFile(item.Xml.ContainingProject.FullPath));
            }

            foreach (var definition in project.ItemDefinitions.Values.OrderBy(type => type.ItemType, StringComparer.Ordinal))
            {
                foreach (var metadata in definition.Metadata.OrderBy(metadata => metadata.Name, StringComparer.Ordinal))
                    _values.Add($"definition {definition.ItemType} {metadata.Name}={metadata.EvaluatedValue}");
            }

            ObserveResolution(project);
            foreach (var reference in project.GetItems("ProjectReference"))
            {
                var path = Path.GetFullPath(reference.EvaluatedInclude, project.DirectoryPath);
                _references.Add(path);
                if (File.Exists(path) && !LoadedProjectExtensions.Contains(Path.GetExtension(path), PathComparer))
                    _doubt ??= $"it references '{Path.GetFileName(path)}', which is not loaded";
            }

            if (!isLoad)
                return;
            _doubt ??= FindDoubt(project, IsSdkFile)
                       ?? LoadTargets.FindDoubt(project, IsSdkFile, file =>
                       {
                           _contents.Add(file);
                           _listedFolders.Add(file);
                       });
        }

        private void ObserveItemFile(Project project, ProjectItem item, bool isDeclaredBySdk)
        {
            // A load writes to these folders itself, and the SDK lists what it writes there.
            if (TryResolve(item.EvaluatedInclude, project.DirectoryPath) is { } path
                && !(isDeclaredBySdk && IsOutput(project, path)))
                _contents.Add(path);
            if (TryResolve(item.GetMetadataValue("HintPath"), project.DirectoryPath) is { } hint)
                _presences.Add(hint);
            if (!item.ItemType.Equals("Reference", StringComparison.OrdinalIgnoreCase))
                return;

            // The reference search also looks for the name beside the output and in the project's folder.
            var name = item.EvaluatedInclude.Split(',')[0].Trim();
            foreach (var folder in new[] { project.GetPropertyValue("OutDir"), project.DirectoryPath })
            {
                foreach (var extension in AssemblyExtensions)
                {
                    if (TryResolve(Path.Combine(folder, name + extension), project.DirectoryPath) is { } candidate)
                        _presences.Add(candidate);
                }
            }
        }

        private static bool IsOutput(Project project, string path) =>
            OutputFolderProperties
                .Select(name => TryResolve(project.GetPropertyValue(name), project.DirectoryPath))
                .Any(folder => folder is not null && PackageBuildFiles.IsWithin(path, folder));

        // The files that the SDK looks for without an item that names them.
        private void ObserveResolution(Project project)
        {
            foreach (var property in new[] { "TargetPath", "TargetRefPath" })
            {
                if (TryResolve(project.GetPropertyValue(property), project.DirectoryPath) is { } output)
                    _presences.Add(output);
            }

            if (TryResolve(project.GetPropertyValue("NetCoreTargetingPackRoot"), project.DirectoryPath) is { } packs
                && Directory.Exists(packs))
            {
                _presences.Add(packs);
                foreach (var pack in Directory.EnumerateDirectories(packs))
                    _presences.UnionWith(Directory.EnumerateDirectories(pack));
            }
        }

        private bool IsInPackage(string file)
        {
            for (var folder = Path.GetDirectoryName(file); folder is not null; folder = Path.GetDirectoryName(folder))
            {
                if (_packages.Contains(folder))
                    return true;
            }

            return false;
        }

        // The SDK writes the current commit into every assembly.
        private void ObserveGit(string directory)
        {
            for (var folder = directory; folder is not null; folder = Path.GetDirectoryName(folder))
            {
                var git = Path.Combine(folder, ".git");
                if (!Path.Exists(git))
                    continue;

                const string gitDirectoryPrefix = "gitdir:";
                const string branchPrefix = "ref:";
                if (File.Exists(git))
                {
                    _contents.Add(git);
                    git = Path.GetFullPath(File.ReadAllText(git).Trim()[gitDirectoryPrefix.Length..].Trim(), folder);
                }

                var common = Path.Combine(git, "commondir");
                var shared = File.Exists(common) ? Path.GetFullPath(File.ReadAllText(common).Trim(), git) : git;
                var head = Path.Combine(git, "HEAD");
                _contents.Add(head);
                _contents.Add(Path.Combine(shared, "packed-refs"));
                if (File.Exists(head)
                    && File.ReadAllText(head).Trim() is { } current
                    && current.StartsWith(branchPrefix, StringComparison.Ordinal))
                    _contents.Add(Path.Combine(shared, current[branchPrefix.Length..].Trim()));
                return;
            }
        }

        private void ObserveRestore(Project project)
        {
            var assets = project.GetPropertyValue("ProjectAssetsFile");
            if (assets.Length == 0)
                assets = Path.Combine(project.GetPropertyValue("MSBuildProjectExtensionsPath"), "project.assets.json");
            if (TryResolve(assets, project.DirectoryPath) is not { } restored)
                return;
            _contents.Add(restored);
            if (_restoreResults.Add(restored) && File.Exists(restored))
                ObservePackages(restored);
        }

        private void ObservePackages(string restored)
        {
            try
            {
                using var stream = File.OpenRead(restored);
                using var document = JsonDocument.Parse(stream);
                var roots = document.RootElement.GetProperty("packageFolders").EnumerateObject()
                    .Select(folder => folder.Name)
                    .ToArray();
                foreach (var library in document.RootElement.GetProperty("libraries").EnumerateObject()
                             .Where(library => library.Value.GetProperty("type").GetString() == "package"))
                {
                    var folder = library.Value.GetProperty("path").GetString()!;
                    foreach (var root in roots)
                    {
                        var directory = Path.GetFullPath(folder, Path.GetFullPath(root));
                        if (!_presences.Add(directory) || !Directory.Exists(directory))
                            continue;
                        _packages.Add(directory);
                        _presences.UnionWith(library.Value.GetProperty("files").EnumerateArray()
                            .Select(file => file.GetString()!)
                            .Where(file => AssemblyExtensions.Contains(Path.GetExtension(file), PathComparer))
                            .Select(file => Path.GetFullPath(file, directory)));
                    }
                }
            }
            catch (Exception exception) when (exception is JsonException or KeyNotFoundException)
            {
                _doubt ??= $"'{restored}' could not be read";
            }
        }

        private static string? FindDoubt(Project project, Func<string, bool> isSdkFile)
        {
            foreach (var name in OpaqueProperties)
            {
                if (project.GetProperty(name) is { } property
                    && property.EvaluatedValue.Trim() is { Length: > 0 } value
                    && !value.Equals("false", StringComparison.OrdinalIgnoreCase)
                    && !(property.Xml is { } xml && isSdkFile(xml.ContainingProject.FullPath)))
                    return $"project '{Path.GetFileName(project.FullPath)}' sets '{name}'";
            }

            if (RealBuildSettings.BuildsReferencesDifferently(project))
                return $"project '{Path.GetFileName(project.FullPath)}' gives a reference its own properties or targets";
            var machineItem = project.Items.FirstOrDefault(item =>
                MachineItems.Contains(item.ItemType, StringComparer.OrdinalIgnoreCase)
                || (item.ItemType.Equals("Reference", StringComparison.OrdinalIgnoreCase)
                    && project.GetPropertyValue("TargetFrameworkIdentifier") == ".NETFramework"
                    && item.GetMetadataValue("HintPath").Length == 0
                    && !isSdkFile(item.Xml.ContainingProject.FullPath)));
            return machineItem is null
                ? null
                : $"project '{Path.GetFileName(project.FullPath)}' uses '{machineItem.EvaluatedInclude}' of this computer";
        }

        private async Task<string> HashAsync(CancellationToken cancellationToken)
        {
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            foreach (var value in _values)
                Append(hash, value);
            foreach (var path in _contents.Order(PathComparer))
            {
                Append(hash, path);
                Append(hash, await ReadStateAsync(path, cancellationToken));
            }

            foreach (var path in _presences.Order(PathComparer))
            {
                Append(hash, path);
                Append(hash, Path.Exists(path) ? "present" : Missing);
            }

            return Convert.ToHexString(hash.GetHashAndReset());
        }

        private async Task<string> ReadStateAsync(string path, CancellationToken cancellationToken)
        {
            if (Directory.Exists(path))
            {
                var files = new StringBuilder("directory");
                if (!_listedFolders.Contains(path))
                    return files.ToString();
                foreach (var file in Directory.EnumerateFiles(path).Order(PathComparer))
                    files.Append('|').Append(Path.GetFileName(file));
                return files.ToString();
            }

            if (!File.Exists(path))
                return Missing;
            await using var stream = new FileStream(
                path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return Convert.ToHexString(await SHA256.HashDataAsync(stream, cancellationToken));
        }

        private static void Append(IncrementalHash hash, string value)
        {
            hash.AppendData(Encoding.UTF8.GetBytes(value));
            hash.AppendData([0]);
        }

        private static string? TryResolve(string path, string directory)
        {
            if (string.IsNullOrWhiteSpace(path) || path.IndexOfAny(Path.GetInvalidPathChars()) >= 0)
                return null;
            return Path.GetFullPath(PackageBuildFiles.WithSystemSeparators(path.Trim()), directory);
        }

        private static string[] Split(string values) =>
            values.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    }
}
