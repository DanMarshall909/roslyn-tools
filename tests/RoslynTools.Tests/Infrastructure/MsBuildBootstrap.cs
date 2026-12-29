using System.Reflection;
using System.Text.Json;
using Microsoft.Build.Locator;
using Shouldly;

namespace RoslynTools.Tests.Infrastructure;

public class MsBuildBootstrap
{
    private static readonly string[] HostVersions = ["9.0.1", "10.0.0", "10.0.12"];

    [Fact]
    public void The_newest_host_resolver_of_an_installation_comes_first()
    {
        var root = Directory.CreateTempSubdirectory("rt-host-resolver-");
        try
        {
            RoslynTools.MsBuildBootstrap.FindHostResolvers(root.FullName).ShouldBeEmpty();
            var resolvers = HostVersions.Select(version =>
            {
                var directory = root.CreateSubdirectory(Path.Combine("host", "fxr", version));
                var resolver = Path.Combine(directory.FullName, "hostfxr.dll");
                File.WriteAllText(resolver, string.Empty);
                return resolver;
            }).ToArray();
            root.CreateSubdirectory(Path.Combine("host", "fxr", "11.0.0"));

            RoslynTools.MsBuildBootstrap.FindHostResolvers(root.FullName)
                .ShouldBe(resolvers.Reverse(), "a version folder without the library is passed over");
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public void versionless_sdk_object_is_valid_and_can_reach_scoped_resolution()
    {
        var directory = Path.Combine(
            Path.GetTempPath(),
            $"rt-versionless-sdk-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var globalJsonPath = Path.Combine(directory, "global.json");
            File.WriteAllText(globalJsonPath, """
                {"sdk":{"allowPrerelease":true,"paths":[]}}
                """);

            var request = RoslynTools.MsBuildBootstrap.InspectSdkRequest(directory);

            request.State.ShouldBe(DoctorSdkRequestState.Valid);
            request.GlobalJsonPath.ShouldBe(globalJsonPath);
            request.RequestedVersion.ShouldBeNull();
            request.Diagnostic.ShouldBeNull();
            RoslynTools.MsBuildBootstrap.SelectRegistrationPath(request.State, scopedInstanceFound: true)
                .ShouldBe(MsBuildRegistrationPath.ScopedInstance);
        }
        finally
        {
            TestDirectories.DeleteRecursive(directory);
        }
    }

    [Fact]
    public void versioned_sdk_object_preserves_the_requested_version()
    {
        var directory = Path.Combine(
            Path.GetTempPath(),
            $"rt-versioned-sdk-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            File.WriteAllText(Path.Combine(directory, "global.json"), """
                {"sdk":{"version":"10.0.201","allowPrerelease":true}}
                """);

            var request = RoslynTools.MsBuildBootstrap.InspectSdkRequest(directory);

            request.State.ShouldBe(DoctorSdkRequestState.Valid);
            request.RequestedVersion.ShouldBe("10.0.201");
        }
        finally
        {
            TestDirectories.DeleteRecursive(directory);
        }
    }

    [Fact]
    public void whitespace_sdk_version_is_invalid()
    {
        var directory = Path.Combine(
            Path.GetTempPath(),
            $"rt-whitespace-sdk-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            File.WriteAllText(Path.Combine(directory, "global.json"), """
                {"sdk":{"version":"   "}}
                """);

            var request = RoslynTools.MsBuildBootstrap.InspectSdkRequest(directory);

            request.State.ShouldBe(DoctorSdkRequestState.Invalid);
            request.RequestedVersion.ShouldBeNull();
            request.Diagnostic.ShouldNotBeNull();
            request.Diagnostic!.ShouldContain("non-empty string");
        }
        finally
        {
            TestDirectories.DeleteRecursive(directory);
        }
    }

    [Theory]
    [InlineData(nameof(DoctorSdkRequestState.Absent), false, nameof(MsBuildRegistrationPath.UnscopedFallback))]
    [InlineData(nameof(DoctorSdkRequestState.Valid), false, nameof(MsBuildRegistrationPath.RequestedSdkUnavailable))]
    [InlineData(nameof(DoctorSdkRequestState.Invalid), false, nameof(MsBuildRegistrationPath.RequestedSdkUnavailable))]
    [InlineData(nameof(DoctorSdkRequestState.Absent), true, nameof(MsBuildRegistrationPath.ScopedInstance))]
    [InlineData(nameof(DoctorSdkRequestState.Valid), true, nameof(MsBuildRegistrationPath.ScopedInstance))]
    public void unscoped_sdk_fallback_is_forbidden_when_global_json_is_authoritative(
        string requestState,
        bool scopedInstanceFound,
        string expected)
    {
        RoslynTools.MsBuildBootstrap.SelectRegistrationPath(
                Enum.Parse<DoctorSdkRequestState>(requestState),
                scopedInstanceFound)
            .ShouldBe(Enum.Parse<MsBuildRegistrationPath>(expected));
    }

    [Fact]
    public void finds_preferred_instance_returns_dot_net_sdk_when_available()
    {
        var instance = RoslynTools.MsBuildBootstrap.FindPreferredInstance();

        // On any machine with a .NET SDK installed (CI included), we expect
        // a DotNetSdk instance rather than a VS/.NET Framework one.
        instance.ShouldNotBeNull();
        instance.DiscoveryType.ShouldBe(DiscoveryType.DotNetSdk);
    }

    [Fact]
    public void the_sdk_resolved_from_global_json_wins_over_a_newer_one()
    {
        var resolved = SdkInstance(new Version(8, 0, 428));
        var newer = SdkInstance(new Version(10, 0, 405));

        RoslynTools.MsBuildBootstrap.SelectPreferredInstance([resolved, newer])
            .ShouldBeSameAs(resolved, "MSBuildLocator lists the SDK resolved for the directory first");
    }

    [Fact]
    public void an_instance_that_is_not_a_dotnet_sdk_is_passed_over()
    {
        var visualStudio = Instance(new Version(18, 0, 0), DiscoveryType.VisualStudioSetup);
        var sdk = SdkInstance(new Version(10, 0, 405));

        RoslynTools.MsBuildBootstrap.SelectPreferredInstance([visualStudio, sdk]).ShouldBeSameAs(sdk);
        RoslynTools.MsBuildBootstrap.SelectPreferredInstance([visualStudio]).ShouldBeNull();
    }

    [Fact]
    public void every_installed_sdk_this_process_can_run_is_chosen_when_pinned()
    {
        foreach (var installed in RunnableSdks())
        {
            using var directory = new SdkRequestDirectory(Path.GetFileName(
                Path.TrimEndingDirectorySeparator(installed.MSBuildPath)));

            var chosen = RoslynTools.MsBuildBootstrap.FindPreferredInstance(directory.Root);

            chosen.ShouldNotBeNull().Version.ShouldBe(installed.Version);
        }
    }

    [Fact]
    public void the_newest_sdk_this_process_can_run_is_chosen_without_a_pin()
    {
        using var directory = new SdkRequestDirectory(version: null);

        var chosen = RoslynTools.MsBuildBootstrap.FindPreferredInstance(directory.Root);

        chosen.ShouldNotBeNull().Version.ShouldBe(RunnableSdks().Max(sdk => sdk.Version));
    }

    [Fact]
    public void an_unavailable_pin_selects_no_other_sdk()
    {
        using var directory = new SdkRequestDirectory("99.0.999");

        Should.Throw<InvalidOperationException>(() =>
            RoslynTools.MsBuildBootstrap.FindPreferredInstance(directory.Root));
        RoslynTools.MsBuildBootstrap.SelectRegistrationPath(
                RoslynTools.MsBuildBootstrap.InspectSdkRequest(directory.Root).State,
                scopedInstanceFound: false)
            .ShouldBe(MsBuildRegistrationPath.RequestedSdkUnavailable);
    }

    private static VisualStudioInstance[] RunnableSdks() => MSBuildLocator.QueryVisualStudioInstances()
        .Where(instance => instance.DiscoveryType == DiscoveryType.DotNetSdk)
        .ToArray();

    private static VisualStudioInstance SdkInstance(Version version) => Instance(version, DiscoveryType.DotNetSdk);

    // MSBuildLocator offers no public way to describe an SDK that is not installed here.
    private static VisualStudioInstance Instance(Version version, DiscoveryType discoveryType) =>
        (VisualStudioInstance)Activator.CreateInstance(
            typeof(VisualStudioInstance),
            BindingFlags.Instance | BindingFlags.NonPublic,
            binder: null,
            args: ["fixture", Path.Combine(Path.GetTempPath(), version.ToString()), version, discoveryType],
            culture: null)!;

    /// <summary>A directory outside the repository, so only its own global.json applies.</summary>
    private sealed class SdkRequestDirectory : IDisposable
    {
        internal SdkRequestDirectory(string? version)
        {
            Root = Directory.CreateTempSubdirectory("rt-sdk-request-").FullName;
            if (version is not null)
            {
                File.WriteAllText(
                    Path.Combine(Root, "global.json"),
                    JsonSerializer.Serialize(new { sdk = new { version, rollForward = "disable" } }));
            }
        }

        internal string Root { get; }

        public void Dispose() => TestDirectories.DeleteRecursive(Root);
    }
}
