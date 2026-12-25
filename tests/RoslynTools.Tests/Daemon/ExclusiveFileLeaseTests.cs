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
            _ => cancellation.CancelAsync(),
            cancellation.Token));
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
