using System.Text.Json;
using MangaIngestWithUpscaling.Shared.Data.LibraryManagement;
using MangaIngestWithUpscaling.Shared.Services.Upscaling;
using MangaIngestWithUpscaling.Shared.Services.Upscaling.Spool;

namespace MangaIngestWithUpscaling.Shared.Tests.Services.Upscaling.Spool;

/// <summary>
///     Per-page execution metadata in the spool journal: journaled with the page on commit,
///     restored on adoption, replaced (or dropped) when a page is re-committed, kept untouched on a
///     duplicate re-commit, and tolerated as absent in a legacy record. Metadata never takes part
///     in validation: a record is satisfied by the page file's length and SHA-256 alone.
/// </summary>
public class PageSpoolMetadataTests
{
    [Fact]
    public void Commit_WithMetadata_JournalsItAndRecordsItOnTheAttempt()
    {
        using var env = new SpoolTestEnvironment();
        PageSpoolAttempt attempt = env.Store.OpenOrAdopt(SpoolTestEnvironment.Request());
        PageUpscaleMetadata metadata = Metadata(0, "model-a.onnx");

        Assert.Equal(
            PageSpoolCommitResult.Committed,
            CommitWithMetadata(env.Store, attempt, 0, [1, 2, 3], metadata)
        );

        PageSpoolJournal record = ReadSingleJournalRecord(attempt);
        Assert.NotNull(record.PageUpscaleMetadata);
        Assert.Equal("model-a.onnx", record.PageUpscaleMetadata!.ModelFileName);
        Assert.Equal(
            metadata,
            PageUpscaleMetadataJsonMapping.FromJson(record.PageUpscaleMetadata!)
        );
        Assert.Same(metadata, attempt.PageMetadata[0]);
    }

    [Fact]
    public void Commit_WithoutMetadata_KeepsLegacyLineShape()
    {
        using var env = new SpoolTestEnvironment();
        PageSpoolAttempt attempt = env.Store.OpenOrAdopt(SpoolTestEnvironment.Request());

        Assert.Equal(
            PageSpoolCommitResult.Committed,
            SpoolTestEnvironment.Commit(env.Store, attempt, 0, [1, 2, 3])
        );

        // A legacy line: no metadata property at all, so an older build reading this journal sees
        // exactly the shape it always wrote.
        string line = Assert.Single(File.ReadAllLines(attempt.JournalPath));
        Assert.DoesNotContain("page_upscale_metadata", line, StringComparison.Ordinal);
        Assert.Null(
            JsonSerializer
                .Deserialize(line, PageSpoolJsonContext.Default.PageSpoolJournal)!
                .PageUpscaleMetadata
        );
        Assert.Empty(attempt.PageMetadata);
    }

    [Fact]
    public void LegacyRecord_WithoutMetadataField_AdoptsAsNoMetadata()
    {
        using var env = new SpoolTestEnvironment();
        PageSpoolAttempt attempt = env.Store.OpenOrAdopt(SpoolTestEnvironment.Request());
        Assert.Equal(
            PageSpoolCommitResult.Committed,
            SpoolTestEnvironment.Commit(env.Store, attempt, 0, [1, 2, 3])
        );
        env.Store.CloseAttempt(attempt, PageSpoolState.Committed);

        // Rewrite the record the way a pre-metadata build would have written it: the same
        // length/hash fields, no metadata property. Validation must still accept the page.
        PageSpoolJournal record = ReadSingleJournalRecord(attempt);
        Assert.Null(record.PageUpscaleMetadata);
        File.WriteAllText(
            attempt.JournalPath,
            JsonSerializer.Serialize(
                record with
                {
                    PageUpscaleMetadata = null,
                },
                PageSpoolJsonContext.Default.PageSpoolJournal
            ) + "\n"
        );

        PageSpoolStore later = env.NewStore();
        PageSpoolAttempt adopted = later.OpenOrAdopt(SpoolTestEnvironment.Request());

        Assert.Equal([0], adopted.Completed.ToArray());
        Assert.Equal(3, adopted.PageSizes[0]);
        Assert.Empty(adopted.PageMetadata);
    }

    [Fact]
    public void Adoption_RestoresCommittedMetadata()
    {
        using var env = new SpoolTestEnvironment();
        PageSpoolAttempt attempt = env.Store.OpenOrAdopt(SpoolTestEnvironment.Request());
        PageUpscaleMetadata first = Metadata(0, "model-a.onnx");
        PageUpscaleMetadata second = Metadata(1, "model-b.onnx");
        Assert.Equal(
            PageSpoolCommitResult.Committed,
            CommitWithMetadata(env.Store, attempt, 0, [1, 2], first)
        );
        Assert.Equal(
            PageSpoolCommitResult.Committed,
            CommitWithMetadata(env.Store, attempt, 1, [3], second)
        );
        env.Store.CloseAttempt(attempt, PageSpoolState.Committed);

        PageSpoolStore later = env.NewStore();
        PageSpoolAttempt adopted = later.OpenOrAdopt(SpoolTestEnvironment.Request());

        Assert.Equal([0, 1], adopted.Completed.OrderBy(index => index).ToArray());
        Assert.Equal(2, adopted.PageMetadata.Count);
        // Restored records are new instances built from the journal lines, equal by value.
        Assert.Equal(first, adopted.PageMetadata[0]);
        Assert.Equal(second, adopted.PageMetadata[1]);
        Assert.NotSame(first, adopted.PageMetadata[0]);
    }

    [Fact]
    public void Replacement_ReplacesAttemptMetadataAndJournalRecord()
    {
        using var env = new SpoolTestEnvironment();
        PageSpoolAttempt attempt = env.Store.OpenOrAdopt(SpoolTestEnvironment.Request());
        PageUpscaleMetadata original = Metadata(0, "model-a.onnx");
        PageUpscaleMetadata replacement = Metadata(0, "model-b.onnx");
        Assert.Equal(
            PageSpoolCommitResult.Committed,
            CommitWithMetadata(env.Store, attempt, 0, [1, 2, 3], original)
        );

        // A replacement describes new bytes: its metadata supersedes the old one on the attempt,
        // and the journal keeps the last record per index.
        Assert.Equal(
            PageSpoolCommitResult.Committed,
            CommitWithMetadata(env.Store, attempt, 0, [4, 5, 6, 7], replacement)
        );
        Assert.Same(replacement, attempt.PageMetadata[0]);
        env.Store.CloseAttempt(attempt, PageSpoolState.Committed);

        PageSpoolStore later = env.NewStore();
        PageSpoolAttempt adopted = later.OpenOrAdopt(SpoolTestEnvironment.Request());

        Assert.Equal([0], adopted.Completed.ToArray());
        Assert.Equal(replacement, adopted.PageMetadata[0]);
        // The superseded record was cleaned: one canonical line, carrying the replacement's
        // metadata.
        PageSpoolJournal record = ReadSingleJournalRecord(attempt);
        Assert.Equal(
            replacement,
            PageUpscaleMetadataJsonMapping.FromJson(record.PageUpscaleMetadata!)
        );
    }

    [Fact]
    public void Replacement_WithoutMetadata_DropsAttemptMetadata()
    {
        using var env = new SpoolTestEnvironment();
        PageSpoolAttempt attempt = env.Store.OpenOrAdopt(SpoolTestEnvironment.Request());
        Assert.Equal(
            PageSpoolCommitResult.Committed,
            CommitWithMetadata(env.Store, attempt, 0, [1, 2, 3], Metadata(0, "model-a.onnx"))
        );

        // The replacement carries no metadata: the old entry described bytes that are gone, so it
        // must not survive as if it described the new ones.
        Assert.Equal(
            PageSpoolCommitResult.Committed,
            SpoolTestEnvironment.Commit(env.Store, attempt, 0, [4, 5, 6, 7])
        );

        Assert.False(attempt.PageMetadata.ContainsKey(0));
        // The replacement appended a new record; the last record per index is the authoritative
        // one, and it carries no metadata.
        string[] lines = File.ReadAllLines(attempt.JournalPath);
        PageSpoolJournal record = JsonSerializer.Deserialize(
            lines[^1],
            PageSpoolJsonContext.Default.PageSpoolJournal
        )!;
        Assert.Null(record.PageUpscaleMetadata);
    }

    [Fact]
    public void Duplicate_KeepsTheFirstRecordsMetadata()
    {
        using var env = new SpoolTestEnvironment();
        PageSpoolAttempt attempt = env.Store.OpenOrAdopt(SpoolTestEnvironment.Request());
        PageUpscaleMetadata first = Metadata(0, "model-a.onnx");
        PageUpscaleMetadata duplicateRun = Metadata(0, "model-b.onnx");
        Assert.Equal(
            PageSpoolCommitResult.Committed,
            CommitWithMetadata(env.Store, attempt, 0, [1, 2, 3], first)
        );

        // Identical bytes: the page already holds them, so the second commit is a duplicate and
        // the first record — and its metadata — stays authoritative.
        Assert.Equal(
            PageSpoolCommitResult.Duplicate,
            CommitWithMetadata(env.Store, attempt, 0, [1, 2, 3], duplicateRun)
        );

        Assert.Same(first, attempt.PageMetadata[0]);
        string line = Assert.Single(File.ReadAllLines(attempt.JournalPath));
        PageSpoolJournal record = JsonSerializer.Deserialize(
            line,
            PageSpoolJsonContext.Default.PageSpoolJournal
        )!;
        Assert.Equal(first, PageUpscaleMetadataJsonMapping.FromJson(record.PageUpscaleMetadata!));
    }

    [Fact]
    public void Duplicate_WithMetadataTheAttemptDoesNotHold_JournalsTheUpdatedRecord()
    {
        using var env = new SpoolTestEnvironment();
        PageSpoolAttempt attempt = env.Store.OpenOrAdopt(SpoolTestEnvironment.Request());

        // The first commit carries no metadata (a legacy build, or the metadata simply arrived
        // late): the page is journaled without it and the attempt holds none.
        Assert.Equal(
            PageSpoolCommitResult.Committed,
            SpoolTestEnvironment.Commit(env.Store, attempt, 0, [1, 2, 3])
        );
        Assert.Empty(attempt.PageMetadata);

        // The same bytes come back with metadata: the duplicate must not discard it. An updated
        // record (same length/hash, plus the metadata) is appended — the duplicate still wins the
        // return value, and the last structurally valid record per index is the authoritative one.
        PageUpscaleMetadata late = Metadata(0, "model-late.onnx");
        Assert.Equal(
            PageSpoolCommitResult.Duplicate,
            CommitWithMetadata(env.Store, attempt, 0, [1, 2, 3], late)
        );

        Assert.Same(late, attempt.PageMetadata[0]);
        string[] lines = File.ReadAllLines(attempt.JournalPath);
        Assert.Equal(2, lines.Length);
        PageSpoolJournal appended = JsonSerializer.Deserialize(
            lines[^1],
            PageSpoolJsonContext.Default.PageSpoolJournal
        )!;
        Assert.Equal(late, PageUpscaleMetadataJsonMapping.FromJson(appended.PageUpscaleMetadata!));

        // On the next load the superseded record is cleaned away and the authoritative one —
        // the updated record — is what adoption restores.
        env.Store.CloseAttempt(attempt, PageSpoolState.Committed);
        PageSpoolStore later = env.NewStore();
        PageSpoolAttempt adopted = later.OpenOrAdopt(SpoolTestEnvironment.Request());

        Assert.Equal([0], adopted.Completed.ToArray());
        Assert.Equal(late, adopted.PageMetadata[0]);
        Assert.Single(File.ReadAllLines(attempt.JournalPath));
    }

    [Fact]
    public async Task ImportPageAsync_WithMetadata_JournalsIt()
    {
        using var env = new SpoolTestEnvironment();
        PageSpoolAttempt attempt = env.Store.OpenOrAdopt(SpoolTestEnvironment.Request());
        string source = Path.Combine(env.Root, "source-page.bin");
        await File.WriteAllBytesAsync(source, [9, 8, 7], TestContext.Current.CancellationToken);
        PageUpscaleMetadata metadata = Metadata(1, "model-c.onnx");

        PageSpoolCommitResult result = await env.Store.ImportPageAsync(
            attempt,
            1,
            source,
            deleteSource: true,
            0,
            TestContext.Current.CancellationToken,
            metadata
        );

        Assert.Equal(PageSpoolCommitResult.Committed, result);
        Assert.Same(metadata, attempt.PageMetadata[1]);
        PageSpoolJournal record = ReadSingleJournalRecord(attempt);
        Assert.Equal(1, record.Index);
        Assert.Equal(
            metadata,
            PageUpscaleMetadataJsonMapping.FromJson(record.PageUpscaleMetadata!)
        );
    }

    private static PageSpoolCommitResult CommitWithMetadata(
        PageSpoolStore store,
        PageSpoolAttempt attempt,
        int pageIndex,
        byte[] content,
        PageUpscaleMetadata metadata
    )
    {
        string tempPath;
        using (FileStream stream = store.BeginPageWrite(attempt, pageIndex, out tempPath))
        {
            stream.Write(content);
        }

        return store.CommitPage(attempt, pageIndex, tempPath, 0, metadata);
    }

    private static PageSpoolJournal ReadSingleJournalRecord(PageSpoolAttempt attempt)
    {
        string line = Assert.Single(File.ReadAllLines(attempt.JournalPath));
        return JsonSerializer.Deserialize(line, PageSpoolJsonContext.Default.PageSpoolJournal)!;
    }

    private static PageUpscaleMetadata Metadata(int pageIndex, string modelFileName) =>
        new()
        {
            PageIndex = pageIndex,
            Model = UpscaleModel.Unknown,
            ModelFileName = modelFileName,
            UpscalerVersion = "test-version",
            ExecutionSide = UpscaleExecutionSide.Worker,
            UpscaledAtUtc = new DateTime(2026, 3, 4, 5, 6, 7, DateTimeKind.Utc),
            OriginalWidth = 100,
            OriginalHeight = 150,
            PreprocessedWidth = 90,
            PreprocessedHeight = 135,
            UpscaledWidth = 200,
            UpscaledHeight = 300,
            ScaleFactor = ScaleFactor.TwoX,
            MaxDimension = 1000,
            MaxDimensionSelected = true,
            MaxDimensionApplied = false,
            SmartDownscaleFactor = 0.5,
            IsGrayscale = true,
        };
}
