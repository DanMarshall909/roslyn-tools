using System.CommandLine;
using System.CommandLine.Help;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.Extensions.DependencyInjection;
using RoslynTools.Services;
using Shouldly;

namespace RoslynTools.Tests;

/// <summary>
///     Unit tests for App.RegisterGlobalOptions — extracted helper (US-033).
///     Verifies that the global options are registered on a RootCommand by name,
///     without needing to run the full middleware pipeline.
/// </summary>
public sealed class AppRegistration
{
    [Fact]
    public void registers_global_options_adds_json_option()
    {
        var root = new RootCommand("test");

        App.RegisterGlobalOptions(root);

        root.Options.ShouldContain(o => o.BareName() == "json");
    }

    [Fact]
    public void registers_global_options_adds_llm_option()
    {
        var root = new RootCommand("test");

        App.RegisterGlobalOptions(root);

        root.Options.ShouldContain(o => o.BareName() == "llm");
    }

    [Fact]
    public void registers_global_options_adds_markdown_option()
    {
        var root = new RootCommand("test");

        App.RegisterGlobalOptions(root);

        root.Options.ShouldContain(o => o.BareName() == "markdown");
    }

    [Fact]
    public void registers_global_options_adds_yaml_option()
    {
        var root = new RootCommand("test");

        App.RegisterGlobalOptions(root);

        root.Options.ShouldContain(o => o.BareName() == "yaml");
    }

    [Fact]
    public void registers_global_options_adds_decisions_option()
    {
        var root = new RootCommand("test");

        App.RegisterGlobalOptions(root);

        root.Options.ShouldContain(o => o.BareName() == "decisions");
    }

    [Fact]
    public void registers_global_options_does_not_retain_unreleased_strict_json_alias()
    {
        var root = new RootCommand("test");

        App.RegisterGlobalOptions(root);

        root.Options.ShouldNotContain(o => o.BareName() == "strict-json");
    }

    [Fact]
    public void registers_global_options_adds_show_workspace_warnings_option()
    {
        var root = new RootCommand("test");

        App.RegisterGlobalOptions(root);

        root.Options.ShouldContain(o => o.BareName() == "show-workspace-warnings");
    }

    [Fact]
    public void registers_global_options_adds_explicit_full_workspace_evidence_option()
    {
        var root = new RootCommand("test");

        App.RegisterGlobalOptions(root);

        root.Options.ShouldContain(o => o.BareName() == "full-workspace-evidence");
    }

    [Fact]
    public void registers_global_options_adds_invocation_scoped_repository_trust_option()
    {
        var root = new RootCommand("test");

        App.RegisterGlobalOptions(root);

        root.Options.ShouldContain(o => o.BareName() == "trust-repository");
    }

    [Fact]
    public void registers_global_options_registers_exactly_expected_options()
    {
        var root = new RootCommand("test");

        App.RegisterGlobalOptions(root);

        // RootCommand brings its own --help and --version; this test pins rt's global options.
        var names = root.Options
            .Where(o => o is not HelpOption and not VersionOption)
            .Select(o => o.BareName())
            .ToHashSet();
        names.ShouldBe(new HashSet<string>
            {
                "json",
                "llm",
                "markdown",
                "yaml",
                "relax-json",
                "decisions",
                "show-workspace-warnings",
                "full-workspace-evidence",
                "no-suggest",
                "trust-repository"
            });
    }

    [Fact]
    public void registers_services_by_marker_interface()
    {
        var services = new ServiceCollection();
        services.AddLogging();

        RoslynTools.Bootstrap.RegisterServices(services);

        using var provider = services.BuildServiceProvider();
        provider.GetRequiredService<MigrateToIOptionsService>().ShouldNotBeNull();
        provider.GetServices<IRtService>().ShouldContain(service => service is MigrateToIOptionsService);
    }

    [Fact]
    public void resolves_every_concrete_service()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        RoslynTools.Bootstrap.RegisterServices(services);

        using var provider = services.BuildServiceProvider();
        var serviceTypes = GetConcreteServiceTypes();

        var unresolved = serviceTypes
            .Where(type => provider.GetService(type) is null)
            .Select(type => type.Name)
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToArray();

        unresolved.ShouldBeEmpty();
    }

    [Fact]
    public void every_concrete_service_implements_the_marker_interface()
    {
        var missing = GetConcreteServiceTypes()
            .Where(type => !typeof(IRtService).IsAssignableFrom(type))
            .Select(type => type.Name)
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToArray();

        missing.ShouldBeEmpty();
    }

    [Fact]
    public void writes_solution_changes_through_the_injected_writer()
    {
        var repoRoot = FindRepoRoot();
        var serviceFiles = Directory.EnumerateFiles(
            Path.Combine(repoRoot, "src", "RoslynTools", "Services"),
            "*.cs",
            SearchOption.TopDirectoryOnly);

        var directUsages = serviceFiles
            .Where(path => !Path.GetFileName(path).Equals("SolutionChangeWriter.cs", StringComparison.Ordinal))
            .Where(path =>
                File.ReadAllText(path).Contains("SolutionWriter.PreviewChangesAsync", StringComparison.Ordinal))
            .Select(path => Path.GetRelativePath(repoRoot, path))
            .OrderBy(path => path, StringComparer.Ordinal)
            .ToArray();

        directUsages.ShouldBeEmpty();
    }

    [Fact]
    public void resolves_symbols_through_injected_services()
    {
        var repoRoot = FindRepoRoot();
        var serviceFiles = Directory.EnumerateFiles(
            Path.Combine(repoRoot, "src", "RoslynTools", "Services"),
            "*.cs",
            SearchOption.TopDirectoryOnly);

        var directUsages = serviceFiles
            .Where(path => !Path.GetFileName(path).Equals("SymbolResolutionService.cs", StringComparison.Ordinal))
            .Where(path => !Path.GetFileName(path).Equals("DocumentLocatorService.cs", StringComparison.Ordinal))
            .Where(path =>
            {
                var text = File.ReadAllText(path);
                return CSharpSyntaxTree.ParseText(text)
                    .GetRoot()
                    .DescendantNodes()
                    .OfType<MemberAccessExpressionSyntax>()
                    .Any(access => access.Expression.ToString()
                        is "SymbolLocator" or "SymbolDocumentLocator");
            })
            .Select(path => Path.GetRelativePath(repoRoot, path))
            .OrderBy(path => path, StringComparer.Ordinal)
            .ToArray();

        directUsages.ShouldBeEmpty();
    }

    private static string FindRepoRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            if (File.Exists(Path.Combine(directory.FullName, "RoslynTools.slnx")))
                return directory.FullName;

            directory = directory.Parent;
        }

        throw new InvalidOperationException("Could not locate repository root.");
    }

    private static Type[] GetConcreteServiceTypes()
    {
        return typeof(MigrateToIOptionsService).Assembly.GetTypes()
            .Where(type => type is { IsClass: true, IsAbstract: false }
                           && type.Namespace == "RoslynTools.Services"
                           && type.Name.EndsWith("Service", StringComparison.Ordinal))
            .ToArray();
    }
}
