using RoslynTools.Daemon.Rpc;
using Shouldly;

namespace RoslynTools.Tests.Daemon;

public sealed class ExclusiveFileLeaseTests : IDisposable
{
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(30);
    private readonly string _directory = Path.Combine(Path.GetTempPath(), $"rt-lease-{Guid.NewGuid():N}");

    private string LockFile => Path.Combine(_directory, "engine.lock");

    [Fact]
    public void Only_one_owner_can_hold_a_lease()
    {
        using var first = ExclusiveFileLease.TryAcquire(LockFile);

        first.ShouldNotBeNull();
        ExclusiveFileLease.TryAcquire(LockFile).ShouldBeNull();
        ExclusiveFileLease.IsHeld(LockFile).ShouldBeTrue();
    }

    [Fact]
    public void A_released_lease_is_free_again()
    {
        ExclusiveFileLease.TryAcquire(LockFile)!.Dispose();

        ExclusiveFileLease.IsHeld(LockFile).ShouldBeFalse();
    }

    [Fact]
    public async Task A_waiter_asks_the_owner_to_release_and_then_takes_over()
    {
        using var deadline = new CancellationTokenSource(TestTimeout);
        var owner = ExclusiveFileLease.TryAcquire(LockFile)!;

        using var next = await ExclusiveFileLease.AcquireAsync(
            LockFile,
            TestTimeout,
            _ =>
            {
                owner.Dispose();
                return Task.CompletedTask;
            },
            deadline.Token);

        ExclusiveFileLease.IsHeld(LockFile).ShouldBeTrue();
    }

    [Fact]
    public async Task Waiting_can_be_cancelled()
    {
        using var owner = ExclusiveFileLease.TryAcquire(LockFile);
        using var cancellation = new CancellationTokenSource();

        await Should.ThrowAsync<OperationCanceledException>(() => ExclusiveFileLease.AcquireAsync(
            LockFile,
            TestTimeout,
            _ => cancellation.CancelAsync(),
            cancellation.Token));
    }

    [Fact]
    public async Task A_wait_that_never_ends_becomes_an_error_that_names_the_lock()
    {
        using var owner = ExclusiveFileLease.TryAcquire(LockFile);

        var error = await Should.ThrowAsync<EngineUnavailableException>(
            () => ExclusiveFileLease.AcquireAsync(LockFile, limit: TimeSpan.Zero));

        error.Message.ShouldContain(LockFile);
        error.Message.ShouldContain("Nothing ran");
    }

    [Fact]
    public void A_lock_file_that_cannot_be_opened_is_a_failure_and_not_somebody_elses_lease()
    {
        Directory.CreateDirectory(LockFile);

        Should.Throw<Exception>(() => ExclusiveFileLease.IsHeld(LockFile))
            .ShouldBeAssignableTo<SystemException>();
    }

    [Fact]
    public void A_socket_stays_with_its_state_directory_unless_the_path_is_too_long()
    {
        const int longerThanAnySocketPath = 200;
        var deep = "/" + new string('d', longerThanAnySocketPath);

        DaemonStatePaths.CreateSocketPath("dan", "/home/dan/.rt")
            .ShouldBe(Path.Combine("/home/dan/.rt", "daemon.sock"));
        DaemonStatePaths.CreateSocketPath("dan", deep)
            .ShouldBe($"/tmp/{DaemonStatePaths.CreatePipeName("dan", deep)}.sock");
    }

    [Fact]
    public void Each_user_and_state_directory_has_its_own_pipe()
    {
        var name = DaemonStatePaths.CreatePipeName("dan", "state");

        DaemonStatePaths.CreatePipeName("dan", "state").ShouldBe(name);
        DaemonStatePaths.CreatePipeName("ann", "state").ShouldNotBe(name);
        DaemonStatePaths.CreatePipeName("dan", "other").ShouldNotBe(name);
    }

    public void Dispose()
    {
        if (Directory.Exists(_directory))
        {
            Directory.Delete(_directory, recursive: true);
        }
    }
}
