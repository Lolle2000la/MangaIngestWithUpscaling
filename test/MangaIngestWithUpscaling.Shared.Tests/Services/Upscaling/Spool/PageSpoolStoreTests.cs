using System.Text.Json;
using MangaIngestWithUpscaling.Shared.Services.Upscaling.Spool;

namespace MangaIngestWithUpscaling.Shared.Tests.Services.Upscaling.Spool;

public class PageSpoolStoreTests
{
    [Fact]
    public void Open_CreatesAttemptWithManifestStateAndLock()
    {
        using var env = new SpoolTestEnvironment();
        PageSpoolAttempt attempt = env.Store.OpenOrAdopt(SpoolTestEnvironment.Request());

        Assert.False(attempt.Adopted);
        Assert.Equal(PageSpoolState.Active, attempt.State);
        Assert.True(File.Exists(Path.Combine(attempt.Directory, "manifest.json")));
        Assert.Equal("Active", File.ReadAllText(Path.Combine(attempt.Directory, "STATE")));
        Assert.True(Directory.Exists(attempt.PagesDirectory));
        Assert.Equal(1, env.Store.OpenAttemptCount);

        // The attempt is locked for its whole life: a second acquisition fails.
        Assert.Null(PageSpoolAttemptLock.TryAcquire(attempt.Directory));
    }

    [Fact]
    public void OpenOrAdopt_SameStoreTwice_ReturnsTheSameAttempt()
    {
        using var env = new SpoolTestEnvironment();
        PageSpoolOpenRequest request = SpoolTestEnvironment.Request();

        PageSpoolAttempt first = env.Store.OpenOrAdopt(request);
        PageSpoolAttempt second = env.Store.OpenOrAdopt(request);

        Assert.Same(first, second);
        Assert.Equal(1, env.Store.OpenAttemptCount);
    }

    [Fact]
    public void OpenOrAdopt_SecondStoreInstance_ContendsOnTheLockedAttempt()
    {
        using var env = new SpoolTestEnvironment();
        PageSpoolOpenRequest request = SpoolTestEnvironment.Request();
        env.Store.OpenOrAdopt(request);

        PageSpoolStore other = env.NewStore();
        Assert.Throws<PageSpoolContentionException>(() =>
        {
            _ = other.OpenOrAdopt(request);
        });
    }

    [Fact]
    public void OpenOrAdopt_LockedAttemptOfAnotherOwner_ThrowsContentionNotCompeting()
    {
        using var env = new SpoolTestEnvironment();

        // Build the attempt directory by hand, exactly as a crashed-but-still-locked owner left it,
        // and hold the lock from this test.
        string taskDir = Path.Combine(env.SpoolDirectory, "k-task-1");
        string attemptDir = Path.Combine(taskDir, "attempt-123");
        Directory.CreateDirectory(Path.Combine(attemptDir, "pages"));
        WriteManifest(attemptDir, schemaVersion: 1);
        File.WriteAllText(Path.Combine(attemptDir, "STATE"), "Active");
        using FileStream holder = new(
            Path.Combine(attemptDir, "attempt.lock"),
            FileMode.OpenOrCreate,
            FileAccess.ReadWrite,
            FileShare.None
        );

        Assert.Throws<PageSpoolContentionException>(() =>
        {
            _ = env.Store.OpenOrAdopt(SpoolTestEnvironment.Request());
        });

        // The contender was not deleted, quarantined or worked around.
        Assert.True(Directory.Exists(attemptDir));
        Assert.Single(Directory.GetDirectories(taskDir));
    }

    [Fact]
    public void OpenOrAdopt_AttemptSealedBetweenStateReadAndProbe_CreatesFreshAttempt()
    {
        using var env = new SpoolTestEnvironment();
        PageSpoolOpenRequest request = SpoolTestEnvironment.Request();
        PageSpoolAttempt sealedAttempt = env.Store.OpenOrAdopt(request);

        // Close the attempt in the exact window between the scan's STATE read (which saw Active)
        // and its probe acquiring the attempt lock: Close writes Published before releasing the
        // lock, so the probe now succeeds on an attempt that was just sealed.
        PageSpoolStore challenger = env.NewStore();
        bool closedInWindow = false;
        challenger.BeforeAttemptProbeForTests = directory =>
        {
            if (string.Equals(directory, sealedAttempt.Directory, StringComparison.Ordinal))
            {
                env.Store.CloseAttempt(sealedAttempt, PageSpoolState.Published);
                closedInWindow = true;
            }
        };

        PageSpoolAttempt opened = challenger.OpenOrAdopt(request);

        Assert.True(closedInWindow);
        Assert.False(opened.Adopted);
        Assert.NotEqual(sealedAttempt.Directory, opened.Directory);
        Assert.Equal(PageSpoolState.Active, opened.State);
        Assert.Equal(
            "Published",
            File.ReadAllText(Path.Combine(sealedAttempt.Directory, "STATE")).Trim()
        );
        Assert.Equal("Active", File.ReadAllText(Path.Combine(opened.Directory, "STATE")).Trim());
    }

    [Fact]
    public void OpenOrAdopt_AttemptBecomesTerminalAfterCandidateProbe_SkipsAndCreatesFreshAttempt()
    {
        using var env = new SpoolTestEnvironment();
        PageSpoolOpenRequest request = SpoolTestEnvironment.Request();

        // An unlocked Active attempt a crashed owner left behind: the scan probes it as a candidate.
        string taskDir = Path.Combine(env.SpoolDirectory, "k-task-1");
        string attemptDir = Path.Combine(taskDir, "attempt-1");
        Directory.CreateDirectory(Path.Combine(attemptDir, "pages"));
        WriteManifest(attemptDir, schemaVersion: 1);
        File.WriteAllText(Path.Combine(attemptDir, "STATE"), "Active");

        // Seal it after the probe released the lock, in the window before adoption acquires it.
        bool terminalInAdoptWindow = false;
        env.Store.BeforeAdoptAttemptLockForTests = directory =>
        {
            if (string.Equals(directory, attemptDir, StringComparison.Ordinal))
            {
                File.WriteAllText(Path.Combine(attemptDir, "STATE"), "Published");
                terminalInAdoptWindow = true;
            }
        };

        PageSpoolAttempt opened = env.Store.OpenOrAdopt(request);

        Assert.True(terminalInAdoptWindow);
        Assert.False(opened.Adopted);
        Assert.NotEqual(attemptDir, opened.Directory);
        Assert.Equal(PageSpoolState.Active, opened.State);
        Assert.Equal("Published", File.ReadAllText(Path.Combine(attemptDir, "STATE")).Trim());
        Assert.Equal("Active", File.ReadAllText(Path.Combine(opened.Directory, "STATE")).Trim());
    }

    [Fact]
    public void ShutdownGracefully_PreservesDirectoryInterruptsStateAndLetsANewStoreAdopt()
    {
        using var env = new SpoolTestEnvironment();
        PageSpoolAttempt attempt = env.Store.OpenOrAdopt(SpoolTestEnvironment.Request());
        Assert.Equal(
            PageSpoolCommitResult.Committed,
            SpoolTestEnvironment.Commit(env.Store, attempt, 0, [1, 2, 3])
        );
        string directory = attempt.Directory;

        env.Store.ShutdownGracefully();

        Assert.True(env.Store.IsShutDown);
        Assert.Equal(0, env.Store.OpenAttemptCount);
        Assert.True(Directory.Exists(directory));
        Assert.Equal("Interrupted", File.ReadAllText(Path.Combine(directory, "STATE")));
        Assert.Throws<PageSpoolException>(() =>
        {
            _ = env.Store.OpenOrAdopt(SpoolTestEnvironment.Request());
        });

        // A later store instance re-adopts the completed pages.
        PageSpoolStore later = env.NewStore();
        PageSpoolAttempt adopted = later.OpenOrAdopt(SpoolTestEnvironment.Request());
        Assert.True(adopted.Adopted);
        Assert.Equal(PageSpoolState.Active, adopted.State);
        Assert.Equal([0], adopted.Completed.ToArray());
        Assert.Equal(3, adopted.TotalBytes);
        Assert.Equal(3, adopted.PageSizes[0]);
    }

    [Fact]
    public void Adoption_ReusesOnlyJournalTrustedPages()
    {
        using var env = new SpoolTestEnvironment();
        PageSpoolAttempt attempt = env.Store.OpenOrAdopt(SpoolTestEnvironment.Request());
        Assert.Equal(
            PageSpoolCommitResult.Committed,
            SpoolTestEnvironment.Commit(env.Store, attempt, 0, [10])
        );
        env.Store.CloseAttempt(attempt, PageSpoolState.Committed);

        // A page file with no journal record (a crash between the move and the append) is not
        // trusted by adoption: the page must be re-committed, not silently reused.
        string unjournaled = attempt.PagePath(1);
        File.WriteAllBytes(unjournaled, [99]);

        PageSpoolStore later = env.NewStore();
        PageSpoolAttempt adopted = later.OpenOrAdopt(SpoolTestEnvironment.Request());
        Assert.Equal([0], adopted.Completed.ToArray());
        Assert.Equal(1, adopted.TotalBytes);

        Assert.Equal(
            PageSpoolCommitResult.Committed,
            SpoolTestEnvironment.Commit(later, adopted, 1, [99])
        );
        Assert.Equal([0, 1], adopted.Completed.OrderBy(i => i).ToArray());
    }

    [Fact]
    public void OpenOrAdopt_IdentityChanged_CreatesNewAttemptAndAbandonsTheOld()
    {
        using var env = new SpoolTestEnvironment();
        PageSpoolAttempt first = env.Store.OpenOrAdopt(
            SpoolTestEnvironment.Request(identity: "old")
        );
        env.Store.CloseAttempt(first, PageSpoolState.Committed);

        PageSpoolAttempt second = env.Store.OpenOrAdopt(
            SpoolTestEnvironment.Request(identity: "new")
        );

        Assert.NotEqual(first.Directory, second.Directory);
        Assert.False(second.Adopted);
        Assert.Equal("Abandoned", File.ReadAllText(Path.Combine(first.Directory, "STATE")));
        Assert.Equal(1, env.Store.OpenAttemptCount);
    }

    [Fact]
    public void OpenOrAdopt_DescriptorMismatch_CreatesNewAttempt()
    {
        using var env = new SpoolTestEnvironment();
        PageSpoolAttempt first = env.Store.OpenOrAdopt(
            SpoolTestEnvironment.Request(pages: [("1.png", "1.png")])
        );
        env.Store.CloseAttempt(first, PageSpoolState.Committed);

        PageSpoolAttempt second = env.Store.OpenOrAdopt(
            SpoolTestEnvironment.Request(pages: [("1.png", "1.png"), ("2.png", "2.png")])
        );

        Assert.NotEqual(first.Directory, second.Directory);
        Assert.Equal("Abandoned", File.ReadAllText(Path.Combine(first.Directory, "STATE")));
    }

    [Fact]
    public void OpenOrAdopt_NewerSchemaManifest_QuarantinesAndStartsFresh()
    {
        using var env = new SpoolTestEnvironment();
        string taskDir = Path.Combine(env.SpoolDirectory, "k-task-1");
        string attemptDir = Path.Combine(taskDir, "attempt-1");
        Directory.CreateDirectory(Path.Combine(attemptDir, "pages"));
        WriteManifest(attemptDir, schemaVersion: PageSpoolManifest.CurrentSchemaVersion + 1);
        File.WriteAllText(Path.Combine(attemptDir, "STATE"), "Active");

        PageSpoolAttempt attempt = env.Store.OpenOrAdopt(SpoolTestEnvironment.Request());

        Assert.False(attempt.Adopted);
        Assert.True(Directory.Exists(attemptDir) is false);
        string quarantineDir = Assert.Single(Directory.GetDirectories(taskDir, "quarantine-*"));
        Assert.Equal(
            PageSpoolState.Quarantined.ToString(),
            File.ReadAllText(Path.Combine(quarantineDir, "STATE")).Trim()
        );
        Assert.Equal(1, env.Store.OpenAttemptCount);
    }

    [Fact]
    public void OpenOrAdopt_CorruptManifest_Quarantines()
    {
        using var env = new SpoolTestEnvironment();
        string taskDir = Path.Combine(env.SpoolDirectory, "k-task-1");
        string attemptDir = Path.Combine(taskDir, "attempt-1");
        Directory.CreateDirectory(Path.Combine(attemptDir, "pages"));
        File.WriteAllText(Path.Combine(attemptDir, "manifest.json"), "{ not json");
        File.WriteAllText(Path.Combine(attemptDir, "STATE"), "Active");

        PageSpoolAttempt attempt = env.Store.OpenOrAdopt(SpoolTestEnvironment.Request());

        Assert.False(attempt.Adopted);
        Assert.Single(Directory.GetDirectories(taskDir, "quarantine-*"));
    }

    [Fact]
    public void OpenOrAdopt_UnsafeTaskKey_IsHashedIntoOnePathComponent()
    {
        using var env = new SpoolTestEnvironment();

        PageSpoolAttempt attempt = env.Store.OpenOrAdopt(
            SpoolTestEnvironment.Request(taskKey: "../../evil")
        );

        string taskDir = Path.GetDirectoryName(attempt.Directory)!;
        string taskName = Path.GetFileName(taskDir);
        Assert.Equal(66, taskName.Length);
        Assert.Matches("^h-[0-9a-f]{64}$", taskName);
        Assert.Equal(
            Path.GetFullPath(env.SpoolDirectory),
            Path.GetFullPath(Path.GetDirectoryName(taskDir)!)
        );
    }

    [Theory]
    [InlineData(".hidden")]
    [InlineData("deleting-old")]
    [InlineData("quarantine-old")]
    [InlineData("attempt-old")]
    public void SanitizeTaskKey_NeverProducesAReservedPrefix(string taskKey)
    {
        string sanitized = PageSpoolStore.SanitizeTaskKey(taskKey);

        Assert.StartsWith("k-", sanitized, StringComparison.Ordinal);
        Assert.False(sanitized.StartsWith('.'), sanitized);
        Assert.False(sanitized.StartsWith("deleting-", StringComparison.Ordinal));
        Assert.False(sanitized.StartsWith("quarantine-", StringComparison.Ordinal));
        Assert.False(sanitized.StartsWith("attempt-", StringComparison.Ordinal));
    }

    [Fact]
    public void SanitizeTaskKey_HashedFallbackCannotCollideWithALiteralKey()
    {
        string literalKey = "h-" + new string('a', 64);
        string sanitizedLiteral = PageSpoolStore.SanitizeTaskKey(literalKey);
        string sanitizedUnsafe = PageSpoolStore.SanitizeTaskKey("../../" + literalKey);

        Assert.Equal("k-" + literalKey, sanitizedLiteral);
        Assert.StartsWith("h-", sanitizedUnsafe, StringComparison.Ordinal);
        Assert.NotEqual(sanitizedLiteral, sanitizedUnsafe);
        Assert.Equal(sanitizedUnsafe, PageSpoolStore.SanitizeTaskKey("../../" + literalKey));
    }

    [Fact]
    public void CommitPage_OverBudget_LeavesTempAndRejects()
    {
        using var env = new SpoolTestEnvironment();
        PageSpoolAttempt attempt = env.Store.OpenOrAdopt(
            SpoolTestEnvironment.Request(maxTaskBytes: 100)
        );

        string tempPath;
        using (FileStream stream = env.Store.BeginPageWrite(attempt, 0, out tempPath))
        {
            stream.Write(new byte[150]);
        }

        Assert.Equal(
            PageSpoolCommitResult.OverBudget,
            env.Store.CommitPage(attempt, 0, tempPath, maxBytes: 0)
        );
        Assert.True(File.Exists(tempPath));
        Assert.Empty(attempt.Completed);

        // A caller-supplied smaller budget rejects too.
        Assert.Equal(
            PageSpoolCommitResult.OverBudget,
            env.Store.CommitPage(attempt, 0, tempPath, maxBytes: 10)
        );

        File.Delete(tempPath);
    }

    [Fact]
    public void CommitPage_ClosedAttempt_ReturnsAttemptClosed()
    {
        using var env = new SpoolTestEnvironment();
        PageSpoolAttempt attempt = env.Store.OpenOrAdopt(SpoolTestEnvironment.Request());
        env.Store.CloseAttempt(attempt, PageSpoolState.Committed);

        Assert.Equal(
            PageSpoolCommitResult.AttemptClosed,
            env.Store.CommitPage(attempt, 0, "/nonexistent", 0)
        );
        Assert.Throws<PageSpoolException>(() =>
        {
            _ = env.Store.BeginPageWrite(attempt, 0, out _);
        });
    }

    [Fact]
    public void CommitPage_DuplicateIdenticalBytesThenReplacement()
    {
        using var env = new SpoolTestEnvironment();
        PageSpoolAttempt attempt = env.Store.OpenOrAdopt(SpoolTestEnvironment.Request());

        Assert.Equal(
            PageSpoolCommitResult.Committed,
            SpoolTestEnvironment.Commit(env.Store, attempt, 0, [1, 2, 3])
        );
        Assert.Equal(
            PageSpoolCommitResult.Duplicate,
            SpoolTestEnvironment.Commit(env.Store, attempt, 0, [1, 2, 3])
        );
        Assert.Equal(3, attempt.TotalBytes);

        // Changed bytes replace the page; the journal keeps the last record per index.
        Assert.Equal(
            PageSpoolCommitResult.Committed,
            SpoolTestEnvironment.Commit(env.Store, attempt, 0, [4, 5])
        );
        Assert.Equal(2, attempt.TotalBytes);

        string[] lines = File.ReadAllLines(attempt.JournalPath);
        Assert.Equal(2, lines.Length);
        PageSpoolJournal last = JsonSerializer.Deserialize(
            lines[^1],
            PageSpoolJsonContext.Default.PageSpoolJournal
        )!;
        Assert.Equal(2, last.Length);
    }

    [Fact]
    public void CommitPage_DuplicateIdenticalBytes_DeletesTempAndKeepsOneJournalRecord()
    {
        using var env = new SpoolTestEnvironment();
        PageSpoolAttempt attempt = env.Store.OpenOrAdopt(SpoolTestEnvironment.Request());
        Assert.Equal(
            PageSpoolCommitResult.Committed,
            SpoolTestEnvironment.Commit(env.Store, attempt, 0, [1, 2, 3])
        );

        string tempPath = WriteTemp(env.Store, attempt, 0, [1, 2, 3]);
        Assert.True(File.Exists(tempPath));

        Assert.Equal(
            PageSpoolCommitResult.Duplicate,
            env.Store.CommitPage(attempt, 0, tempPath, maxBytes: 0)
        );

        Assert.False(File.Exists(tempPath));
        Assert.Empty(Directory.EnumerateFiles(attempt.PagesDirectory, "*.tmp*"));
        Assert.Single(File.ReadAllLines(attempt.JournalPath));
        Assert.Equal([0], attempt.Completed.ToArray());
        Assert.Equal(3, attempt.TotalBytes);
    }

    [Fact]
    public void CommitPage_UnjournaledIdenticalPage_RepairsOnceAndDeletesTemp()
    {
        using var env = new SpoolTestEnvironment();
        PageSpoolAttempt attempt = env.Store.OpenOrAdopt(SpoolTestEnvironment.Request());

        // A crash between the move into place and the journal append leaves the page file on disk
        // with no journal record naming it.
        File.WriteAllBytes(attempt.PagePath(0), [5, 6, 7]);

        string tempPath = WriteTemp(env.Store, attempt, 0, [5, 6, 7]);
        Assert.Equal(
            PageSpoolCommitResult.Committed,
            env.Store.CommitPage(attempt, 0, tempPath, maxBytes: 0)
        );

        Assert.False(File.Exists(tempPath));
        Assert.Empty(Directory.EnumerateFiles(attempt.PagesDirectory, "*.tmp*"));
        Assert.Equal([0], attempt.Completed.ToArray());
        Assert.Equal(3, attempt.TotalBytes);
        Assert.Single(File.ReadAllLines(attempt.JournalPath));

        // A later identical commit is a duplicate: no second journal record and no temp left.
        string duplicateTemp = WriteTemp(env.Store, attempt, 0, [5, 6, 7]);
        Assert.Equal(
            PageSpoolCommitResult.Duplicate,
            env.Store.CommitPage(attempt, 0, duplicateTemp, maxBytes: 0)
        );
        Assert.False(File.Exists(duplicateTemp));
        Assert.Single(File.ReadAllLines(attempt.JournalPath));
        Assert.Equal(3, attempt.TotalBytes);
    }

    [Fact]
    public void Recovery_UnjournaledPageCommit_LeavesNoOrphanTempAndJournalsOnce()
    {
        using var env = new SpoolTestEnvironment();
        PageSpoolAttempt attempt = env.Store.OpenOrAdopt(SpoolTestEnvironment.Request());
        Assert.Equal(
            PageSpoolCommitResult.Committed,
            SpoolTestEnvironment.Commit(env.Store, attempt, 0, [1])
        );
        env.Store.CloseAttempt(attempt, PageSpoolState.Committed);

        // The crashed writer had moved page 1 into place but died before journalling it.
        File.WriteAllBytes(attempt.PagePath(1), [2, 3]);

        PageSpoolStore later = env.NewStore();
        PageSpoolAttempt adopted = later.OpenOrAdopt(SpoolTestEnvironment.Request());
        Assert.Equal([0], adopted.Completed.ToArray());

        string tempPath = WriteTemp(later, adopted, 1, [2, 3]);
        Assert.Equal(
            PageSpoolCommitResult.Committed,
            later.CommitPage(adopted, 1, tempPath, maxBytes: 0)
        );

        Assert.False(File.Exists(tempPath));
        Assert.Empty(Directory.EnumerateFiles(adopted.PagesDirectory, "*.tmp*"));
        Assert.Equal([0, 1], adopted.Completed.OrderBy(i => i).ToArray());
        Assert.Equal(2, File.ReadAllLines(adopted.JournalPath).Length);
        Assert.Equal(new byte[] { 2, 3 }, File.ReadAllBytes(adopted.PagePath(1)));
    }

    [Fact]
    public void CommitPage_ConcurrentCommits_SerializeIntoOneJournal()
    {
        using var env = new SpoolTestEnvironment();
        PageSpoolAttempt attempt = env.Store.OpenOrAdopt(
            SpoolTestEnvironment.Request(
                pages: Enumerable.Range(0, 8).Select(i => ($"{i}.png", $"{i}.png")).ToArray()
            )
        );

        Parallel.For(0, 8, i =>
            Assert.Equal(
                PageSpoolCommitResult.Committed,
                SpoolTestEnvironment.Commit(
                    env.Store,
                    attempt,
                    i,
                    Enumerable.Repeat((byte)i, i + 1).ToArray()
                )
            )
        );

        Assert.Equal(8, attempt.Completed.Count);
        Assert.Equal(36, attempt.TotalBytes); // 1+2+...+8
        Assert.Equal(8, File.ReadAllLines(attempt.JournalPath).Length);
        Assert.Equal(36, env.Store.ApproxTotalBytes);
    }

    [Fact]
    public async Task ImportPageAsync_CommitsAndHonoursDeleteSource()
    {
        using var env = new SpoolTestEnvironment();
        PageSpoolAttempt attempt = env.Store.OpenOrAdopt(SpoolTestEnvironment.Request());
        string source = Path.Combine(env.Root, "external-page.bin");
        await File.WriteAllBytesAsync(source, [7, 7], TestContext.Current.CancellationToken);

        PageSpoolCommitResult result = await env.Store.ImportPageAsync(
            attempt,
            0,
            source,
            deleteSource: true,
            maxBytes: 0,
            TestContext.Current.CancellationToken
        );

        Assert.Equal(PageSpoolCommitResult.Committed, result);
        Assert.False(File.Exists(source));
        Assert.True(File.Exists(attempt.PagePath(0)));
        Assert.Equal([0], attempt.Completed.ToArray());
    }

    [Fact]
    public async Task ImportPageAsync_OverBudget_KeepsSourceAndDropsTemp()
    {
        using var env = new SpoolTestEnvironment();
        PageSpoolAttempt attempt = env.Store.OpenOrAdopt(
            SpoolTestEnvironment.Request(maxTaskBytes: 10)
        );
        string source = Path.Combine(env.Root, "external-page.bin");
        await File.WriteAllBytesAsync(source, new byte[50], TestContext.Current.CancellationToken);

        PageSpoolCommitResult result = await env.Store.ImportPageAsync(
            attempt,
            0,
            source,
            deleteSource: true,
            maxBytes: 0,
            TestContext.Current.CancellationToken
        );

        Assert.Equal(PageSpoolCommitResult.OverBudget, result);
        Assert.True(File.Exists(source));
        Assert.Equal(50, new FileInfo(source).Length);
        Assert.Empty(Directory.EnumerateFiles(attempt.PagesDirectory, "*.tmp*"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ImportPageAsync_DuplicateIdenticalBytes_DeletesTempAndHonoursDeleteSource(
        bool deleteSource
    )
    {
        using var env = new SpoolTestEnvironment();
        PageSpoolAttempt attempt = env.Store.OpenOrAdopt(SpoolTestEnvironment.Request());
        string first = Path.Combine(env.Root, "first-page.bin");
        await File.WriteAllBytesAsync(first, [7, 7], TestContext.Current.CancellationToken);
        Assert.Equal(
            PageSpoolCommitResult.Committed,
            await env.Store.ImportPageAsync(
                attempt,
                0,
                first,
                deleteSource,
                maxBytes: 0,
                TestContext.Current.CancellationToken
            )
        );

        string second = Path.Combine(env.Root, "second-page.bin");
        await File.WriteAllBytesAsync(second, [7, 7], TestContext.Current.CancellationToken);
        PageSpoolCommitResult result = await env.Store.ImportPageAsync(
            attempt,
            0,
            second,
            deleteSource,
            maxBytes: 0,
            TestContext.Current.CancellationToken
        );

        Assert.Equal(PageSpoolCommitResult.Duplicate, result);
        Assert.Equal(!deleteSource, File.Exists(second));
        Assert.Empty(Directory.EnumerateFiles(attempt.PagesDirectory, "*.tmp*"));
        Assert.Equal([0], attempt.Completed.ToArray());
        Assert.Single(File.ReadAllLines(attempt.JournalPath));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ImportPageAsync_UnjournaledIdenticalPage_RepairsAndDeletesTemp(
        bool deleteSource
    )
    {
        using var env = new SpoolTestEnvironment();
        PageSpoolAttempt attempt = env.Store.OpenOrAdopt(SpoolTestEnvironment.Request());
        File.WriteAllBytes(attempt.PagePath(0), [4, 4]);

        string source = Path.Combine(env.Root, "external-page.bin");
        await File.WriteAllBytesAsync(source, [4, 4], TestContext.Current.CancellationToken);
        PageSpoolCommitResult result = await env.Store.ImportPageAsync(
            attempt,
            0,
            source,
            deleteSource,
            maxBytes: 0,
            TestContext.Current.CancellationToken
        );

        Assert.Equal(PageSpoolCommitResult.Committed, result);
        Assert.Equal(!deleteSource, File.Exists(source));
        Assert.Empty(Directory.EnumerateFiles(attempt.PagesDirectory, "*.tmp*"));
        Assert.Equal([0], attempt.Completed.ToArray());
        Assert.Single(File.ReadAllLines(attempt.JournalPath));
        Assert.Equal(2, attempt.TotalBytes);
    }

    [Fact]
    public async Task ImportPageAsync_OverBudgetWithDeleteSourceFalse_KeepsSourceAndDropsTemp()
    {
        using var env = new SpoolTestEnvironment();
        PageSpoolAttempt attempt = env.Store.OpenOrAdopt(
            SpoolTestEnvironment.Request(maxTaskBytes: 10)
        );
        string source = Path.Combine(env.Root, "external-page.bin");
        await File.WriteAllBytesAsync(source, new byte[50], TestContext.Current.CancellationToken);

        PageSpoolCommitResult result = await env.Store.ImportPageAsync(
            attempt,
            0,
            source,
            deleteSource: false,
            maxBytes: 0,
            TestContext.Current.CancellationToken
        );

        Assert.Equal(PageSpoolCommitResult.OverBudget, result);
        Assert.True(File.Exists(source));
        Assert.Equal(50, new FileInfo(source).Length);
        Assert.Empty(Directory.EnumerateFiles(attempt.PagesDirectory, "*.tmp*"));
    }

    [Fact]
    public async Task ImportPageAsync_KeepsSourceWhenDeleteSourceFalse()
    {
        using var env = new SpoolTestEnvironment();
        PageSpoolAttempt attempt = env.Store.OpenOrAdopt(SpoolTestEnvironment.Request());
        string source = Path.Combine(env.Root, "external-page.bin");
        await File.WriteAllBytesAsync(source, [1], TestContext.Current.CancellationToken);

        PageSpoolCommitResult result = await env.Store.ImportPageAsync(
            attempt,
            0,
            source,
            deleteSource: false,
            maxBytes: 0,
            TestContext.Current.CancellationToken
        );

        Assert.Equal(PageSpoolCommitResult.Committed, result);
        Assert.True(File.Exists(source));
    }

    [Fact]
    public void MarkState_WritesStateButKeepsTheLock()
    {
        using var env = new SpoolTestEnvironment();
        PageSpoolAttempt attempt = env.Store.OpenOrAdopt(SpoolTestEnvironment.Request());

        env.Store.MarkState(attempt, PageSpoolState.Interrupted);

        Assert.Equal(PageSpoolState.Interrupted, attempt.State);
        Assert.Equal("Interrupted", File.ReadAllText(Path.Combine(attempt.Directory, "STATE")));
        Assert.Null(PageSpoolAttemptLock.TryAcquire(attempt.Directory));

        // Close still works afterwards and is idempotent.
        env.Store.CloseAttempt(attempt, PageSpoolState.Interrupted);
        env.Store.CloseAttempt(attempt, PageSpoolState.Interrupted);
        Assert.NotNull(PageSpoolAttemptLock.TryAcquire(attempt.Directory));
        PageSpoolAttemptLock.TryAcquire(attempt.Directory)?.Dispose();
    }

    [Fact]
    public async Task ConcurrentOpensOnTheSameStore_SerializeOntoOneAttempt()
    {
        using var env = new SpoolTestEnvironment();
        PageSpoolOpenRequest request = SpoolTestEnvironment.Request();

        Task<PageSpoolAttempt?> TryOpen()
        {
            return Task.Run(() =>
            {
                try
                {
                    return env.Store.OpenOrAdopt(request);
                }
                catch (PageSpoolContentionException)
                {
                    return null;
                }
            });
        }

        PageSpoolAttempt?[] results = await Task.WhenAll(TryOpen(), TryOpen());

        // What must never happen is two live attempts for one task key on one store: every opener
        // either serialized onto the winning attempt or was told it is busy.
        Assert.Contains(results, attempt => attempt is not null);
        Assert.Equal(1, env.Store.OpenAttemptCount);
        Assert.Single(
            results
                .Where(attempt => attempt is not null)
                .Select(attempt => attempt!.Directory)
                .Distinct()
        );
    }

    private static string WriteTemp(
        PageSpoolStore store,
        PageSpoolAttempt attempt,
        int pageIndex,
        byte[] content
    )
    {
        using FileStream stream = store.BeginPageWrite(attempt, pageIndex, out string tempPath);
        stream.Write(content);
        return tempPath;
    }

    private static void WriteManifest(string attemptDir, int schemaVersion)
    {
        var manifest = new PageSpoolManifest
        {
            SchemaVersion = schemaVersion,
            TaskKey = "task-1",
            TaskId = 1,
            AttemptId = Path.GetFileName(attemptDir),
            CreatedUtc = DateTime.UtcNow,
            Identity = "identity",
            EngineIdentity = "engine",
            PipelineFingerprint = "pipeline",
            SourceFingerprint = "source",
            Pages =
            [
                new PageSpoolPageDescriptor(0, "1.png", "1.png"),
                new PageSpoolPageDescriptor(1, "2.png", "2.png"),
            ],
        };
        File.WriteAllText(
            Path.Combine(attemptDir, "manifest.json"),
            JsonSerializer.Serialize(manifest, PageSpoolJsonContext.Default.PageSpoolManifest)
        );
    }
}
