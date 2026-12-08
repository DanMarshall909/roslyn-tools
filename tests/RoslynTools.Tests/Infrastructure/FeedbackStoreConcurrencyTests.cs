using RoslynTools.Feedback;
using Shouldly;

namespace RoslynTools.Tests.Infrastructure;

public class FeedbackStoreConcurrencyTests
{
    [Fact]
    public async Task parallel_feedback_add_calls_produce_distinct_ids_and_persist_every_entry()
    {
        const int parallelCallCount = 16;

        using var workspace = new ConcurrencyWorkspace();
        using (workspace.UseCurrentDirectory())
        {
            // Each task mirrors the `rt feedback add` handler: build an entry with an
            // initial (stale) id and let FeedbackStore.Append allocate a unique id
            // under lock. This is the same code path FeedbackCommand.BuildAdd drives.
            var ids = await Task.WhenAll(Enumerable.Range(0, parallelCallCount)
                .Select(i => Task.Run(() => FeedbackStore.Append(new FeedbackEntry
                {
                    Id = string.Empty,
                    Type = "user-feedback",
                    Timestamp = DateTimeOffset.UtcNow.ToString("O"),
                    Description = $"parallel add #{i}"
                }))));

            ids.Distinct(StringComparer.Ordinal).Count().ShouldBe(parallelCallCount);

            var all = FeedbackStore.LoadAll();
            all.Count.ShouldBe(parallelCallCount);

            var expected = Enumerable.Range(1, parallelCallCount)
                .Select(n => $"FB-{n:D3}")
                .OrderBy(s => s, StringComparer.Ordinal)
                .ToArray();
            all.Select(e => e.Id).OrderBy(s => s, StringComparer.Ordinal).ToArray()
                .ShouldBe(expected);
        }
    }

    [Fact]
    public async Task append_retries_when_an_existing_store_temporarily_blocks_replacement()
    {
        if (!OperatingSystem.IsWindows())
            return;

        using var workspace = new ConcurrencyWorkspace();
        using (workspace.UseCurrentDirectory())
        {
            FeedbackStore.Append(new FeedbackEntry
            {
                Type = "user-feedback",
                Description = "existing entry"
            });

            using var reader = new FileStream(
                workspace.StorePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read);

            var append = Task.Run(() => FeedbackStore.Append(new FeedbackEntry
            {
                Type = "user-feedback",
                Description = "wait for replace"
            }));

            await Task.Delay(TimeSpan.FromMilliseconds(100));
            append.IsCompleted.ShouldBeFalse();

            reader.Dispose();
            (await append.WaitAsync(TimeSpan.FromSeconds(2))).ShouldBe("FB-002");
            FeedbackStore.LoadAll().Select(entry => entry.Id).ShouldBe(["FB-001", "FB-002"]);
            Directory.EnumerateFiles(
                    Path.GetDirectoryName(workspace.StorePath)!,
                    "*.tmp")
                .ShouldBeEmpty();
        }
    }

    [Fact]
    public async Task parallel_report_calls_create_only_one_issue_for_the_same_entry()
    {
        using var workspace = new ConcurrencyWorkspace();
        using (workspace.UseCurrentDirectory())
        {
            FeedbackStore.Append(new FeedbackEntry
            {
                Type = "user-feedback",
                Description = "report me once"
            });
            var createCount = 0;

            async Task<(int Number, string Url)> CreateIssue(
                FeedbackEntry _,
                CancellationToken cancellationToken)
            {
                Interlocked.Increment(ref createCount);
                await Task.Delay(50, cancellationToken);
                return (72, "https://github.com/example/repository/issues/72");
            }

            var results = await Task.WhenAll(
                FeedbackStore.ReportOnceAsync("FB-001", CreateIssue),
                FeedbackStore.ReportOnceAsync("FB-001", CreateIssue));

            createCount.ShouldBe(1);
            results.Count(result => result.AlreadyReported).ShouldBe(1);
            results.Count(result => !result.AlreadyReported).ShouldBe(1);
            results.ShouldAllBe(result => result.Entry.GitHubIssueNumber == 72);
            FeedbackStore.TryGetById("FB-001")!.GitHubIssueNumber.ShouldBe(72);
        }
    }

    [Fact]
    public async Task report_waits_beyond_the_legacy_lock_timeout_for_an_in_flight_process()
    {
        using var workspace = new ConcurrencyWorkspace();
        using (workspace.UseCurrentDirectory())
        {
            FeedbackStore.Append(new FeedbackEntry
            {
                Type = "user-feedback",
                Description = "wait for the active reporter"
            });
            using var existingProcessLock = new FileStream(
                workspace.StoreLockPath,
                FileMode.OpenOrCreate,
                FileAccess.ReadWrite,
                FileShare.None,
                1,
                FileOptions.None);

            var started = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var report = Task.Run(async () =>
            {
                started.SetResult();
                return await FeedbackStore.ReportOnceAsync(
                    "FB-001",
                    (_, _) => Task.FromResult((
                        72,
                        "https://github.com/example/repository/issues/72")));
            });

            await started.Task;
            await Task.Delay(TimeSpan.FromSeconds(4));
            report.IsCompleted.ShouldBeFalse();

            existingProcessLock.Dispose();
            var result = await report.WaitAsync(TimeSpan.FromSeconds(2));
            result.AlreadyReported.ShouldBeFalse();
            result.Entry.GitHubIssueNumber.ShouldBe(72);
        }
    }

    [Fact]
    public async Task report_lock_wait_honors_cancellation()
    {
        using var workspace = new ConcurrencyWorkspace();
        using (workspace.UseCurrentDirectory())
        {
            FeedbackStore.Append(new FeedbackEntry
            {
                Type = "user-feedback",
                Description = "cancel the waiter"
            });
            using var existingProcessLock = new FileStream(
                workspace.StoreLockPath,
                FileMode.OpenOrCreate,
                FileAccess.ReadWrite,
                FileShare.None,
                1,
                FileOptions.None);
            using var cancellation = new CancellationTokenSource();

            var started = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var report = Task.Run(async () =>
            {
                started.SetResult();
                return await FeedbackStore.ReportOnceAsync(
                    "FB-001",
                    (_, _) => Task.FromResult((
                        72,
                        "https://github.com/example/repository/issues/72")),
                    cancellation.Token);
            });

            await started.Task;
            cancellation.CancelAfter(TimeSpan.FromMilliseconds(100));
            await Should.ThrowAsync<OperationCanceledException>(() => report);
        }
    }

    [Fact]
    public async Task report_uses_one_store_path_when_the_working_directory_changes_mid_operation()
    {
        using var sourceWorkspace = new ConcurrencyWorkspace();
        using var unrelatedWorkspace = new ConcurrencyWorkspace();
        using (sourceWorkspace.UseCurrentDirectory())
        {
            FeedbackStore.Append(new FeedbackEntry
            {
                Type = "user-feedback",
                Description = "keep this report in its original store"
            });

            await FeedbackStore.ReportOnceAsync(
                "FB-001",
                (_, _) =>
                {
                    Directory.SetCurrentDirectory(unrelatedWorkspace.Root);
                    return Task.FromResult((
                        72,
                        "https://github.com/example/repository/issues/72"));
                });

            Directory.SetCurrentDirectory(sourceWorkspace.Root);
            var stored = FeedbackStore.TryGetById("FB-001");
            stored.ShouldNotBeNull();
            stored.GitHubIssueNumber.ShouldBe(72);

            Directory.SetCurrentDirectory(unrelatedWorkspace.Root);
            FeedbackStore.LoadAll().ShouldBeEmpty();
        }
    }

    [Fact]
    public void missing_store_directory_is_not_treated_as_lock_contention()
    {
        var exception = new DirectoryNotFoundException("The feedback directory disappeared.");

        FeedbackStore.IsStoreLockContention(exception).ShouldBeFalse();
    }

    private sealed class ConcurrencyWorkspace : IDisposable
    {
        private readonly string _previousDirectory;

        public ConcurrencyWorkspace()
        {
            Root = Path.Combine(Path.GetTempPath(), $"rt-feedback-conc-{Guid.NewGuid():N}");
            Directory.CreateDirectory(Path.Combine(Root, "ralph"));
            _previousDirectory = Directory.GetCurrentDirectory();
        }

        public string Root { get; }

        public string StoreLockPath => Path.Combine(Root, "ralph", "feedback.json.lock");

        public string StorePath => Path.Combine(Root, "ralph", "feedback.json");

        public IDisposable UseCurrentDirectory()
        {
            Directory.SetCurrentDirectory(Root);
            return new CurrentDirectoryScope(_previousDirectory);
        }

        public void Dispose()
        {
            Directory.SetCurrentDirectory(_previousDirectory);
            try
            {
                TestDirectories.DeleteRecursive(Root);
            }
            catch
            {
                // Best-effort cleanup.
            }
        }

        private sealed class CurrentDirectoryScope(string previousDirectory) : IDisposable
        {
            public void Dispose()
            {
                Directory.SetCurrentDirectory(previousDirectory);
            }
        }
    }
}
