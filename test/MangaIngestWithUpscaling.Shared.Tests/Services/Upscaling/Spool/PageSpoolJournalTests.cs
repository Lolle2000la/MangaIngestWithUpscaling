using System.Text.Json;
using MangaIngestWithUpscaling.Shared.Services.Upscaling.Spool;

namespace MangaIngestWithUpscaling.Shared.Tests.Services.Upscaling.Spool;

public class PageSpoolJournalTests
{
    [Fact]
    public void Adoption_AfterPageReplacement_ReusesAllPagesAndLeavesACleanJournal()
    {
        using var env = new SpoolTestEnvironment();
        PageSpoolAttempt attempt = env.Store.OpenOrAdopt(SpoolTestEnvironment.Request());
        Assert.Equal(
            PageSpoolCommitResult.Committed,
            SpoolTestEnvironment.Commit(env.Store, attempt, 0, [1, 2, 3])
        );
        Assert.Equal(
            PageSpoolCommitResult.Committed,
            SpoolTestEnvironment.Commit(env.Store, attempt, 1, [4, 5])
        );
        // Replace page 0: the journal now holds two records for index 0 and the earlier record's
        // length/hash no longer describe the page file on disk.
        Assert.Equal(
            PageSpoolCommitResult.Committed,
            SpoolTestEnvironment.Commit(env.Store, attempt, 0, [6, 7, 8, 9])
        );
        Assert.Equal(3, File.ReadAllLines(attempt.JournalPath).Length);
        env.Store.CloseAttempt(attempt, PageSpoolState.Committed);

        PageSpoolStore later = env.NewStore();
        PageSpoolAttempt adopted = later.OpenOrAdopt(SpoolTestEnvironment.Request());

        Assert.Equal([0, 1], adopted.Completed.OrderBy(index => index).ToArray());
        Assert.Equal(4, adopted.PageSizes[0]);
        Assert.Equal(2, adopted.PageSizes[1]);
        Assert.Equal(6, adopted.TotalBytes);

        // The superseded record was removed: one canonical record per valid page remains, so a later
        // append starts from a clean journal.
        string[] lines = File.ReadAllLines(attempt.JournalPath);
        Assert.Equal(2, lines.Length);
        PageSpoolJournal[] records = lines
            .Select(line =>
                JsonSerializer.Deserialize(line, PageSpoolJsonContext.Default.PageSpoolJournal)!
            )
            .ToArray();
        Assert.Equal([0, 1], records.Select(record => record.Index).ToArray());

        Assert.Equal(
            PageSpoolCommitResult.Committed,
            SpoolTestEnvironment.Commit(later, adopted, 1, [10])
        );
        Assert.Equal(3, File.ReadAllLines(attempt.JournalPath).Length);
        Assert.Equal([0, 1], adopted.Completed.OrderBy(index => index).ToArray());
    }

    [Fact]
    public void Adoption_MissingPage_DropsOnlyThatPageAndKeepsLaterPages()
    {
        using var env = new SpoolTestEnvironment();
        PageSpoolOpenRequest request = SpoolTestEnvironment.Request(
            pages: [("1.png", "1.png"), ("2.png", "2.png"), ("3.png", "3.png")]
        );
        PageSpoolAttempt attempt = env.Store.OpenOrAdopt(request);
        SpoolTestEnvironment.Commit(env.Store, attempt, 0, [1]);
        SpoolTestEnvironment.Commit(env.Store, attempt, 1, [2]);
        SpoolTestEnvironment.Commit(env.Store, attempt, 2, [3]);
        env.Store.CloseAttempt(attempt, PageSpoolState.Committed);

        File.Delete(attempt.PagePath(1));

        PageSpoolStore later = env.NewStore();
        PageSpoolAttempt adopted = later.OpenOrAdopt(request);

        Assert.Equal([0, 2], adopted.Completed.OrderBy(index => index).ToArray());
        Assert.Equal(2, adopted.TotalBytes);
        Assert.Equal(
            [0, 2],
            File.ReadAllLines(attempt.JournalPath)
                .Select(line =>
                    JsonSerializer
                        .Deserialize(line, PageSpoolJsonContext.Default.PageSpoolJournal)!
                        .Index
                )
                .ToArray()
        );
        Assert.Equal(
            PageSpoolCommitResult.Committed,
            SpoolTestEnvironment.Commit(later, adopted, 1, [9])
        );
        Assert.Equal([0, 1, 2], adopted.Completed.OrderBy(index => index).ToArray());
    }

    [Fact]
    public void Adoption_MismatchedPage_DropsOnlyThatPageAndKeepsLaterPages()
    {
        using var env = new SpoolTestEnvironment();
        PageSpoolOpenRequest request = SpoolTestEnvironment.Request(
            pages: [("1.png", "1.png"), ("2.png", "2.png"), ("3.png", "3.png")]
        );
        PageSpoolAttempt attempt = env.Store.OpenOrAdopt(request);
        SpoolTestEnvironment.Commit(env.Store, attempt, 0, [1]);
        SpoolTestEnvironment.Commit(env.Store, attempt, 1, [2]);
        SpoolTestEnvironment.Commit(env.Store, attempt, 2, [3]);
        env.Store.CloseAttempt(attempt, PageSpoolState.Committed);

        // Page 2's bytes no longer match its authoritative record; pages 0 and 1 still do.
        File.WriteAllBytes(attempt.PagePath(2), [8, 8]);

        PageSpoolStore later = env.NewStore();
        PageSpoolAttempt adopted = later.OpenOrAdopt(request);

        Assert.Equal([0, 1], adopted.Completed.OrderBy(index => index).ToArray());
        Assert.Equal(2, adopted.TotalBytes);
        Assert.Equal(2, File.ReadAllLines(attempt.JournalPath).Length);
    }

    [Fact]
    public void PartialTrailingLine_IgnoredTruncatedAndNextAppendWorks()
    {
        using var env = new SpoolTestEnvironment();
        PageSpoolAttempt attempt = env.Store.OpenOrAdopt(SpoolTestEnvironment.Request());
        Assert.Equal(
            PageSpoolCommitResult.Committed,
            SpoolTestEnvironment.Commit(env.Store, attempt, 0, [1])
        );
        long trustedLength = new FileInfo(attempt.JournalPath).Length;
        env.Store.CloseAttempt(attempt, PageSpoolState.Committed);

        // A torn write: a partial JSON line with no trailing newline.
        File.AppendAllText(attempt.JournalPath, "{\"index\":1,\"file\":\"page_00000001.bin\",");

        PageSpoolStore later = env.NewStore();
        PageSpoolAttempt adopted = later.OpenOrAdopt(SpoolTestEnvironment.Request());

        Assert.Equal([0], adopted.Completed.ToArray());
        Assert.Equal(trustedLength, new FileInfo(attempt.JournalPath).Length);

        // The next append starts on a clean journal and produces two complete lines.
        Assert.Equal(
            PageSpoolCommitResult.Committed,
            SpoolTestEnvironment.Commit(later, adopted, 1, [2])
        );
        Assert.Equal(2, File.ReadAllLines(attempt.JournalPath).Length);
        Assert.Equal([0, 1], adopted.Completed.OrderBy(i => i).ToArray());
    }

    [Fact]
    public void CorruptMiddleLine_StopsTrustFromThereOn()
    {
        using var env = new SpoolTestEnvironment();
        PageSpoolOpenRequest request = SpoolTestEnvironment.Request(
            pages: [("1.png", "1.png"), ("2.png", "2.png"), ("3.png", "3.png")]
        );
        PageSpoolAttempt attempt = env.Store.OpenOrAdopt(request);
        SpoolTestEnvironment.Commit(env.Store, attempt, 0, [1]);
        SpoolTestEnvironment.Commit(env.Store, attempt, 1, [2]);
        SpoolTestEnvironment.Commit(env.Store, attempt, 2, [3]);
        string[] original = File.ReadAllLines(attempt.JournalPath).ToArray();
        env.Store.CloseAttempt(attempt, PageSpoolState.Committed);

        // Corrupt the middle line, keep the trailing one well-formed. Write with explicit "\n":
        // the journal's own lines are newline-terminated that way regardless of host platform.
        File.WriteAllText(
            attempt.JournalPath,
            original[0] + "\n" + "{ broken\n" + original[2] + "\n"
        );
        long expectedTrusted = original[0].Length + 1;

        PageSpoolStore later = env.NewStore();
        PageSpoolAttempt adopted = later.OpenOrAdopt(request);

        Assert.Equal([0], adopted.Completed.ToArray());
        Assert.Equal(expectedTrusted, new FileInfo(attempt.JournalPath).Length);
    }

    [Fact]
    public void HashMismatch_DropsThePageAndTruncates()
    {
        using var env = new SpoolTestEnvironment();
        PageSpoolAttempt attempt = env.Store.OpenOrAdopt(SpoolTestEnvironment.Request());
        SpoolTestEnvironment.Commit(env.Store, attempt, 0, [1, 2, 3]);
        env.Store.CloseAttempt(attempt, PageSpoolState.Committed);

        // The page file no longer matches the journal's SHA-256.
        File.WriteAllBytes(attempt.PagePath(0), [1, 2, 3, 4]);

        PageSpoolStore later = env.NewStore();
        PageSpoolAttempt adopted = later.OpenOrAdopt(SpoolTestEnvironment.Request());

        Assert.Empty(adopted.Completed);
        Assert.Equal(0, adopted.TotalBytes);
        Assert.Equal(0, new FileInfo(attempt.JournalPath).Length);
    }

    [Fact]
    public void LengthMismatch_DropsThePage()
    {
        using var env = new SpoolTestEnvironment();
        PageSpoolAttempt attempt = env.Store.OpenOrAdopt(SpoolTestEnvironment.Request());
        SpoolTestEnvironment.Commit(env.Store, attempt, 0, [1, 2, 3]);
        env.Store.CloseAttempt(attempt, PageSpoolState.Committed);

        // Same bytes prefix but a different length: the journal's recorded length no longer holds.
        File.WriteAllBytes(attempt.PagePath(0), [1, 2]);

        PageSpoolStore later = env.NewStore();
        PageSpoolAttempt adopted = later.OpenOrAdopt(SpoolTestEnvironment.Request());

        Assert.Empty(adopted.Completed);
    }

    [Fact]
    public void UnknownPageIndexRecord_StopsTrust()
    {
        using var env = new SpoolTestEnvironment();
        PageSpoolAttempt attempt = env.Store.OpenOrAdopt(SpoolTestEnvironment.Request());
        SpoolTestEnvironment.Commit(env.Store, attempt, 0, [1]);
        env.Store.CloseAttempt(attempt, PageSpoolState.Committed);

        // Append a record for an index the manifest does not know.
        File.AppendAllText(
            attempt.JournalPath,
            """
            {"index":99,"file":"page_00000099.bin","length":1,"sha256":"0000000000000000000000000000000000000000000000000000000000000000","committed_utc":"2020-01-01T00:00:00Z"}
            """
        );

        PageSpoolStore later = env.NewStore();
        PageSpoolAttempt adopted = later.OpenOrAdopt(SpoolTestEnvironment.Request());

        // The known page before it is still trusted; the unknown record ends trust.
        Assert.Equal([0], adopted.Completed.ToArray());
    }

    [Fact]
    public void Adoption_DeletesOrphanTempFiles()
    {
        using var env = new SpoolTestEnvironment();
        PageSpoolAttempt attempt = env.Store.OpenOrAdopt(SpoolTestEnvironment.Request());
        SpoolTestEnvironment.Commit(env.Store, attempt, 0, [1]);
        env.Store.CloseAttempt(attempt, PageSpoolState.Committed);

        string orphan = Path.Combine(attempt.PagesDirectory, "page_00000001.deadbeef.tmp");
        File.WriteAllBytes(orphan, [9]);

        PageSpoolStore later = env.NewStore();
        _ = later.OpenOrAdopt(SpoolTestEnvironment.Request());

        Assert.False(File.Exists(orphan));
        Assert.Empty(Directory.EnumerateFiles(attempt.PagesDirectory, "*.tmp*"));
    }

    [Fact]
    public async Task LoadAndValidate_MissingJournalIsEmpty()
    {
        using var env = new SpoolTestEnvironment();
        string attemptDir = Path.Combine(env.Root, "empty-attempt");
        Directory.CreateDirectory(Path.Combine(attemptDir, "pages"));

        PageSpoolManifest manifest = new()
        {
            TaskKey = "task-1",
            AttemptId = "empty-attempt",
            Pages = [new PageSpoolPageDescriptor(0, "1.png", "1.png")],
        };

        PageSpoolJournalValidation validation = await PageSpoolJournal.LoadAndValidateAsync(
            attemptDir,
            manifest,
            1024
        );

        Assert.Empty(validation.Pages);
        Assert.False(validation.Truncated);
        Assert.Equal(0, validation.TrustedByteOffset);
    }
}
