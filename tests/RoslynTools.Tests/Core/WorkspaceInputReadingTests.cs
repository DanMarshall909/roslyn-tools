using System.Runtime.InteropServices;
using System.Text;

using RoslynTools.Core;

using Shouldly;

namespace RoslynTools.Tests.Infrastructure;

/// <summary>Which files a check of the workspace inputs reads, and which changes it notices.</summary>
public sealed class WorkspaceInputReadingTests : IDisposable
{
    private const string OriginalContent = "original";
    private const string SameLengthContent = "replaced";

    private readonly string _root = Directory.CreateDirectory(Path.Combine(
        Path.GetTempPath(),
        $"rt-input-reading-{Guid.NewGuid():N}")).FullName;
    private readonly List<string> _read = [];

    public WorkspaceInputReadingTests()
    {
        Write("App.slnx", "<Solution><Project Path=\"src/App/App.csproj\" /></Solution>");
        WriteProject("src/App/App.csproj");
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public async Task binary_that_no_project_can_use_is_not_read()
    {
        var unused = Write("scratch/Unused.dll", OriginalContent);

        await CaptureAsync(StampAvailable);

        _read.ShouldNotContain(unused);
    }

    [Fact]
    public async Task binary_that_no_project_can_use_is_read_when_its_change_time_is_not_known()
    {
        var unused = Write("scratch/Unused.dll", OriginalContent);

        await CaptureAsync(static _ => null);

        _read.ShouldContain(unused);
    }

    [Fact]
    public async Task source_file_outside_the_project_folders_is_still_read()
    {
        var source = Write("scratch/Other.cs", OriginalContent);

        await CaptureAsync(StampAvailable);

        _read.ShouldContain(source);
    }

    [Theory]
    [InlineData("src/App/lib/Used.dll", "")]
    [InlineData("lib/Used.dll", "<Reference Include=\"Used\"><HintPath>../../lib/Used.dll</HintPath></Reference>")]
    [InlineData("lib/Used.dll", "<Reference Include=\"../../lib/Used.dll\" />")]
    [InlineData("lib/Used.dll", "<Reference Include=\"..\\..\\lib\\Used.dll\" />")]
    [InlineData("lib/Used.dll", "<Analyzer Include=\"../../lib/Used.dll\" />")]
    [InlineData("lib/Used.dll", "<Reference Include=\"Used\" HintPath=\"../../lib/Used.dll\" />")]
    [InlineData("lib/Used.dll", "<Reference Include=\"Used\" HintPath=\"$(LibDir)/Used.dll\" />")]
    [InlineData("lib/Used One.dll", "<Reference Include=\"../../lib/Used%20One.dll\" />")]
    [InlineData("lib/Used.dll", "<Reference Include=\"Used\"><HintPath>../../l%69b/Used.dll</HintPath></Reference>")]
    public async Task binary_that_a_project_can_use_is_read(string path, string item)
    {
        WriteProject("src/App/App.csproj", item);
        var used = Write(path, OriginalContent);

        await CaptureAsync(StampAvailable);

        _read.ShouldContain(used);
    }

    [Theory]
    [InlineData("<Reference Include=\"$(LibDir)/Used.dll\" />")]
    [InlineData("<Reference Include=\"$(EveryLibrary)\" />")]
    [InlineData("<Reference Include=\"../../lib/*.dll\" />")]
    [InlineData("<Reference Include=\"../../lib/$(Name).dll\" />")]
    [InlineData("<Reference Include=\"$(MSBuildThisFileDirectory)../../lib/$(Name).dll\" />")]
    [InlineData("<Reference Include=\"Used\"><HintPath>$(LibDir)/Used.dll</HintPath></Reference>")]
    [InlineData("<Analyzer Include=\"$(LibDir)/$(Name).dll\" />")]
    [InlineData("<None Include=\"../../lib/**\" />")]
    [InlineData("<None Include=\"../../other/$(Folder)/../../lib/*.dll\" />")]
    [InlineData("<None Include=\"$(LibDir)/use?.*\" />")]
    [InlineData("<None Include=\"$(LibDir)/**\" />")]
    [InlineData("<None Include=\"$(MSBuildProjectDirectory)/$(RelativeLibDir)*.dll\" />")]
    [InlineData("<Reference Include=\"$([MSBuild]::NormalizePath('$(Root)/lib', 'Used.dll'))\" />")]
    public async Task binary_that_a_project_names_by_a_path_that_is_not_known_is_read(string item)
    {
        WriteProject("src/App/App.csproj", item);
        var used = Write("lib/Used.dll", OriginalContent);

        await CaptureAsync(StampAvailable);

        _read.ShouldContain(used);
    }

    [Fact]
    public async Task binary_that_a_shared_build_file_names_relative_to_each_project_is_read()
    {
        Write(
            "Directory.Build.props",
            "<Project><ItemGroup><Reference Include=\"../../lib/Used.dll\" /></ItemGroup></Project>");
        var used = Write("lib/Used.dll", OriginalContent);

        await CaptureAsync(StampAvailable);

        _read.ShouldContain(used);
    }

    [Fact]
    public async Task binary_that_a_project_extension_file_names_is_read()
    {
        Write(
            "src/App/obj/App.csproj.custom.props",
            "<Project><ItemGroup><Reference Include=\"$(LibDir)/Used.dll\" /></ItemGroup></Project>");
        var used = Write("lib/Used.dll", OriginalContent);

        await CaptureAsync(StampAvailable);

        _read.ShouldContain(used);
    }

    [Theory]
    [InlineData("<ProjectReference Include=\"$(Root)/src/Other/Other.csproj\" />")]
    [InlineData("<ProjectReference Include=\"../Oth*/*.csproj\" />")]
    [InlineData("<ProjectReference Include=\"$(Root)/src/Other/Oth*.csproj\" />")]
    public async Task binary_in_the_folder_of_a_project_referenced_by_a_path_that_is_not_known_is_read(string item)
    {
        WriteProject("src/App/App.csproj", item);
        WriteProject("src/Other/Other.csproj");
        var used = Write("src/Other/lib/Used.dll", OriginalContent);

        await CaptureAsync(StampAvailable);

        _read.ShouldContain(used);
    }

    [Theory]
    [InlineData("<UseArtifactsOutput>true</UseArtifactsOutput>", "artifacts/bin/Gen/debug/Gen.dll")]
    [InlineData("<BaseOutputPath>$(MSBuildThisFileDirectory)out/</BaseOutputPath>", "out/Gen/Gen.dll")]
    [InlineData("<OutputPath>$(MSBuildThisFileDirectory)out/$(Configuration)</OutputPath>", "out/Debug/Gen.dll")]
    [InlineData("<OutDir>$(Somewhere)</OutDir>", "out/Gen.dll")]
    [InlineData("<OutDir>$(MSBuildThisFileDirectory)other/$(Folder)/../../out/</OutDir>", "out/Gen.dll")]
    [InlineData("<OutDir>$(MSBuildThisFileDirectory)other/$(RelativeOutDir)</OutDir>", "out/Gen.dll")]
    [InlineData("<ReferencePath>$(MSBuildThisFileDirectory)other/$(RelativeLibDir)</ReferencePath>", "lib/Used.dll")]
    [InlineData("<ReferencePath>$(MSBuildThisFileDirectory)first;$(MSBuildThisFileDirectory)lib</ReferencePath>", "lib/Used.dll")]
    [InlineData("<AssemblySearchPaths>$(AssemblySearchPaths);$(MSBuildThisFileDirectory)lib</AssemblySearchPaths>", "lib/Used.dll")]
    public async Task binary_in_a_folder_that_projects_build_into_is_read(string property, string path)
    {
        Write("Directory.Build.props", $"<Project><PropertyGroup>{property}</PropertyGroup></Project>");
        var built = Write(path, OriginalContent);

        await CaptureAsync(StampAvailable);

        _read.ShouldContain(built);
    }

    [Fact]
    public async Task binary_in_the_artifacts_folder_that_an_imported_build_file_switches_on_is_read()
    {
        Write("Directory.Build.props", "<Project><Import Project=\"build/Common.props\" /></Project>");
        Write(
            "build/Common.props",
            "<Project><PropertyGroup><UseArtifactsOutput>true</UseArtifactsOutput></PropertyGroup></Project>");
        var built = Write("artifacts/bin/Gen/debug/Gen.dll", OriginalContent);

        await CaptureAsync(StampAvailable);

        _read.ShouldContain(built);
    }

    [Theory]
    [InlineData("<OutputPath>bin/$(Configuration)/</OutputPath>")]
    [InlineData("<OutDir>bin/$(Platform)/$(TargetFramework)/$(RuntimeIdentifier)/$(MSBuildProjectName)/</OutDir>")]
    [InlineData("<AssemblySearchPaths>$(AssemblySearchPaths);lib</AssemblySearchPaths>")]
    public async Task folder_that_a_project_names_does_not_cause_reading_elsewhere(string property)
    {
        Write("src/App/App.csproj", $"<Project><PropertyGroup>{property}</PropertyGroup></Project>");
        var unused = Write("scratch/Unused.dll", OriginalContent);

        await CaptureAsync(StampAvailable);

        _read.ShouldNotContain(unused);
    }

    [Fact]
    public async Task path_that_is_not_known_in_an_unrelated_project_does_not_cause_reading()
    {
        WriteProject("other-checkout/src/Other/Other.csproj", "<Reference Include=\"$(EveryLibrary)\" />");
        var unused = Write("scratch/Unused.dll", OriginalContent);

        await CaptureAsync(StampAvailable);

        _read.ShouldNotContain(unused);
    }

    [Theory]
    [InlineData("<Reference Include=\"System.Xml\" />")]
    [InlineData("<Compile Include=\"$(Shared)/**/*.cs\" />")]
    [InlineData("<None Include=\"$(Shared)/readme.md\" />")]
    [InlineData("<ProjectReference Include=\"$(Engine)/Engine.csproj\" />")]
    [InlineData("<Content Include=\"$(MSBuildThisFileDirectory)runtimes/$(Runtime)/native/other.*\" />")]
    public async Task item_that_cannot_name_a_binary_of_the_repository_does_not_cause_reading(string item)
    {
        WriteProject("src/App/App.csproj", item);
        var unused = Write("scratch/Unused.dll", OriginalContent);

        await CaptureAsync(StampAvailable);

        _read.ShouldNotContain(unused);
    }

    [Fact]
    public async Task project_outside_the_repository_that_the_load_found_is_an_input_itself()
    {
        var unused = Write("scratch/Unused.dll", OriginalContent);
        var outside = Directory.CreateDirectory($"{_root}-outside").FullName;
        try
        {
            var project = Path.Combine(outside, "Engine.csproj");
            File.WriteAllText(project, "<Project />");
            var before = await CaptureAsync(StampAvailable, project);

            File.WriteAllText(project, "<Project></Project>");
            var after = await CaptureAsync(StampAvailable, project);

            _read.ShouldNotContain(unused);
            WorkspaceInputStates.Changed(before.InputStates, after.InputStates).ShouldBe([project]);
        }
        finally
        {
            Directory.Delete(outside, recursive: true);
        }
    }

    [Fact]
    public async Task recent_change_is_stamped_again_after_a_wait()
    {
        var unused = Write("scratch/Unused.dll", OriginalContent);
        var count = 0;

        await CaptureAsync(_ => new FileStamp(
            1,
            default,
            1,
            1,
            (++count == 1 ? DateTime.UtcNow : DateTime.UnixEpoch).ToFileTimeUtc()));

        count.ShouldBe(2);
        _read.ShouldNotContain(unused);
    }

    [Theory]
    [InlineData(0, 2)]
    [InlineData(1, 1)]
    public async Task file_with_a_change_time_that_stays_too_recent_is_read(int hoursAhead, int stampsRead)
    {
        var unused = Write("scratch/Unused.dll", OriginalContent);
        var count = 0;

        await CaptureAsync(_ =>
        {
            count++;
            return new FileStamp(1, default, 1, 1, DateTime.UtcNow.AddHours(hoursAhead).ToFileTimeUtc());
        });

        count.ShouldBe(stampsRead);
        _read.ShouldContain(unused);
    }

    [Fact]
    public async Task binary_in_the_folder_of_a_project_reached_only_by_references_is_read()
    {
        WriteProject("src/App/App.csproj", "<ProjectReference Include=\"../Middle/Middle.csproj\" />");
        WriteProject("src/Middle/Middle.csproj", "<ProjectReference Include=\"../Last/Last.csproj\" />");
        WriteProject("src/Last/Last.csproj");
        var used = Write("src/Last/lib/Used.dll", OriginalContent);

        await CaptureAsync(StampAvailable);

        _read.ShouldContain(used);
    }

    [Fact]
    public async Task binary_in_the_folder_of_a_project_that_shared_build_files_reference_is_read()
    {
        WriteProject("src/Shared/Shared.csproj");
        Write(
            "Directory.Build.targets",
            $"<Project><ItemGroup><ProjectReference Include=\"{Full("src/Shared/Shared.csproj")}\" /></ItemGroup></Project>");
        var used = Write("src/Shared/lib/Used.dll", OriginalContent);

        await CaptureAsync(StampAvailable);

        _read.ShouldContain(used);
    }

    [Fact]
    public async Task binary_in_the_folder_of_an_unrelated_project_is_not_read()
    {
        WriteProject("other-checkout/src/Other/Other.csproj");
        var unused = Write("other-checkout/src/Other/bin/Other.dll", OriginalContent);

        await CaptureAsync(StampAvailable);

        _read.ShouldNotContain(unused);
    }

    [Fact]
    public async Task edit_that_keeps_the_size_and_restores_the_modified_time_of_an_unread_binary_is_noticed()
    {
        var unused = Write("scratch/Unused.dll", OriginalContent);
        var written = File.GetLastWriteTimeUtc(unused);
        var before = await CaptureAsync();

        File.WriteAllText(unused, SameLengthContent);
        File.SetLastWriteTimeUtc(unused, written);
        var after = await CaptureAsync();

        after.Value.ShouldNotBe(before.Value);
        if (OperatingSystem.IsWindows())
            _read.ShouldNotContain(unused);
    }

    [Fact]
    public async Task unchanged_files_give_the_same_result_straight_after_they_were_written()
    {
        Write("scratch/Unused.dll", OriginalContent);

        var before = await CaptureAsync();
        var after = await CaptureAsync();

        after.Value.ShouldBe(before.Value);
    }

    [Fact]
    public async Task changed_added_and_removed_inputs_are_named()
    {
        var changed = Write("src/App/Changed.cs", OriginalContent);
        var removed = Write("src/App/Removed.cs", OriginalContent);
        Write("src/App/Same.cs", OriginalContent);
        var before = await CaptureAsync();

        Write("src/App/Changed.cs", SameLengthContent);
        File.Delete(removed);
        var added = Write("src/App/Added.cs", OriginalContent);
        var after = await CaptureAsync();

        WorkspaceInputStates.Changed(before.InputStates, after.InputStates).ShouldBe([added, changed, removed], ignoreOrder: true);
    }

    [Fact]
    public async Task new_branch_tracking_settings_do_not_change_the_result()
    {
        WriteGitRepository();
        var before = await CaptureAsync();

        File.AppendAllText(
            Full(".git/config"),
            "[branch \"feature/x\"]\n\tremote = origin\n\tmerge = refs/heads/feature/x\n");
        var after = await CaptureAsync();

        after.Reusable.ShouldBeTrue();
        after.Value.ShouldBe(before.Value);
    }

    [Theory]
    [InlineData("[remote \"other\"]\n\turl = https://example.test/other.git\n")]
    [InlineData("[url \"https://example.test/\"]\n\tinsteadOf = branch.\n")]
    [InlineData("[core]\n\tworktree = elsewhere\n")]
    [InlineData("[branches]\n\tother = 1\n")]
    public async Task other_git_settings_after_a_branch_section_still_change_the_result(string settings)
    {
        WriteGitRepository();
        File.AppendAllText(Full(".git/config"), "[branch \"main\"]\n\tremote = origin\n");
        var before = await CaptureAsync();

        File.AppendAllText(Full(".git/config"), settings);
        var after = await CaptureAsync();

        after.Value.ShouldNotBe(before.Value);
        WorkspaceInputStates.Changed(before.InputStates, after.InputStates).ShouldContain(Full(".git/config"));
    }

    [Theory]
    [InlineData("[core]\n\ta = 1\n[branch \"x\"]\n\tremote = o\n[remote \"o\"]\n\turl = u\n", "[core]\n\ta = 1\n[remote \"o\"]\n\turl = u\n")]
    [InlineData("[branch \"x\"]\n# note \\\n[remote \"o\"]\n\turl = u\n", "[remote \"o\"]\n\turl = u\n")]
    [InlineData("[core]\n\ta = 1 \\\n[branch \"x\"]\n\tb = 2\n", "[core]\n\ta = 1 \\\n[branch \"x\"]\n\tb = 2\n")]
    [InlineData("  [ Branch.x ]\r\n\tremote = o\r\n[core]\r\n", "[core]\r\n")]
    [InlineData("[branch]\n\tautoSetupMerge = true", "")]
    [InlineData("[branches]\n\ta = 1\n", "[branches]\n\ta = 1\n")]
    [InlineData("[branch \"x\"] ; note\n\tremote = o\n", "")]
    [InlineData("[branch \"a]b\"]\n\tremote = o\n", "")]
    [InlineData("[branch \"x\"] [core]\n\ta = 1\n", "[branch \"x\"] [core]\n\ta = 1\n")]
    [InlineData("[branch \"x\"]\r[core]\r\ta = 1\r", "[branch \"x\"]\r[core]\r\ta = 1\r")]
    public void only_text_that_is_certainly_a_branch_section_is_left_out(string content, string expected) =>
        Encoding.UTF8.GetString(GitConfigurationContent.WithoutBranchSections(Encoding.UTF8.GetBytes(content)))
            .ShouldBe(expected);

    [Theory]
    [InlineData("local|file:c|branch.x.remote\no|local|file:c|core.bare\nfalse|", "local|file:c|core.bare\nfalse|")]
    [InlineData("local|branch.c|core.bare|", "local|branch.c|core.bare|")]
    [InlineData("", "")]
    [InlineData("local|file:c|", null)]
    [InlineData("local|file:c|core.bare\nfalse", null)]
    public void only_whole_branch_entries_are_left_out(string output, string? expected)
    {
        var kept = GitConfigurationContent.WithoutBranchEntries(Encoding.UTF8.GetBytes(output.Replace('|', '\0')));

        (kept is null ? null : Encoding.UTF8.GetString(kept).Replace('\0', '|')).ShouldBe(expected);
    }

    [Fact]
    public void stamp_is_available_for_a_local_file_on_windows_only()
    {
        var path = Write("scratch/Unused.dll", OriginalContent);

        FileStamp.TryRead(path).HasValue.ShouldBe(RuntimeInformation.IsOSPlatform(OSPlatform.Windows));
    }

    [Theory]
    [InlineData(-1, true)]
    [InlineData(0, false)]
    [InlineData(1, false)]
    public void stamp_is_settled_only_when_a_later_write_must_move_it(int ticksPastSettleTime, bool settled)
    {
        var now = new DateTime(2026, 12, 30, 0, 0, 0, DateTimeKind.Utc);
        var changed = now - FileStamp.SettleTime + TimeSpan.FromTicks(ticksPastSettleTime);

        new FileStamp(1, default, 1, 1, changed.ToFileTimeUtc()).IsSettledAt(now).ShouldBe(settled);
    }

    private static FileStamp? StampAvailable(string path) =>
        new(1, default, new FileInfo(path).Length, 1, DateTime.UnixEpoch.ToFileTimeUtc());

    private Task<WorkspaceInputFingerprintResult> CaptureAsync(
        Func<string, FileStamp?>? readStamp = null,
        params string[] foundProjects)
    {
        var fingerprint = new WorkspaceInputFingerprint(new FixedEnvironmentIdentity())
        {
            ReadStamp = readStamp ?? FileStamp.TryRead,
            ContentRead = _read.Add
        };
        return fingerprint.CaptureRepositoryAsync(
            new TrustedWorkspaceIdentity(Full("App.slnx"), "repository", _root),
            foundProjects,
            CancellationToken.None);
    }

    private void WriteGitRepository()
    {
        Directory.CreateDirectory(Full(".git/objects"));
        Write(".git/HEAD", "ref: refs/heads/main\n");
        Write(".git/refs/heads/main", new string('1', 40) + "\n");
        Write(".git/config", "[remote \"origin\"]\n\turl = https://example.test/one.git\n");
    }

    private void WriteProject(string path, string items = "") => Write(
        path,
        $"""
        <Project Sdk="Microsoft.NET.Sdk">
          <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
          <ItemGroup>{items}</ItemGroup>
        </Project>
        """);

    private string Full(string path) => Path.GetFullPath(Path.Combine(_root, path));

    private string Write(string path, string contents)
    {
        var full = Full(path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, contents);
        return full;
    }

    private sealed class FixedEnvironmentIdentity : IWorkspaceEnvironmentIdentity
    {
        public string Capture() => "sdk";
    }
}
