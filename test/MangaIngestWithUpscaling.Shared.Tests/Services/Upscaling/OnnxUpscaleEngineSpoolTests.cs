using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MangaIngestWithUpscaling.Shared.Configuration;
using MangaIngestWithUpscaling.Shared.Data.LibraryManagement;
using MangaIngestWithUpscaling.Shared.Services.FileSystem;
using MangaIngestWithUpscaling.Shared.Services.ImageProcessing;
using MangaIngestWithUpscaling.Shared.Services.Inference;
using MangaIngestWithUpscaling.Shared.Services.MetadataHandling;
using MangaIngestWithUpscaling.Shared.Services.Upscaling;
using MangaIngestWithUpscaling.Shared.Services.Upscaling.Spool;
using MangaIngestWithUpscaling.Shared.Tests.Infrastructure;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.ML.OnnxRuntime;
using NetVips;
using NSubstitute;
using Xunit;

namespace MangaIngestWithUpscaling.Shared.Tests.Services.Upscaling;

/// <summary>
/// Whole-CBZ local engine integration with the semi-durable page spool: interrupted runs adopt
/// committed pages, untrusted/tampered pages are re-encoded, fingerprint changes start a fresh
/// attempt and terminal limit failures abandon the attempt without publishing.
/// </summary>
public class OnnxUpscaleEngineSpoolTests : IDisposable
{
    private readonly string _root;
    private readonly string _modelsDir;
    private readonly string _spoolDir;
    private readonly string _workDir;
    private readonly List<OnnxSessionFactory> _sessionFactories = [];

    public OnnxUpscaleEngineSpoolTests()
    {
        _root = Directory.CreateTempSubdirectory("onnx_engine_spool").FullName;
        _modelsDir = Path.Combine(_root, "models");
        _spoolDir = Path.Combine(_root, "spool");
        _workDir = Path.Combine(_root, "work");
        Directory.CreateDirectory(_modelsDir);
        Directory.CreateDirectory(_workDir);
        // Tiny fp32 model so the CPU session factory can probe it on hosts without a GPU.
        TinyOnnxModel.WriteNearestUpscaler(_modelsDir, scale: 2, fp16: false);
    }

    public void Dispose()
    {
        foreach (OnnxSessionFactory factory in _sessionFactories)
        {
            try
            {
                factory.Dispose();
            }
            catch { }
        }

        try
        {
            if (Directory.Exists(_root))
            {
                Directory.Delete(_root, recursive: true);
            }
        }
        catch { }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task UpscaleCbzAsync_InterruptedRun_AdoptsCommittedPagesAndPublishesValidArchive()
    {
        string source = CreateImageCbzWithExtras(
            "chapter.cbz",
            [("1.png", 20, 30), ("2.png", 24, 32), ("10.png", 28, 36)],
            ("ComicInfo.xml", "<ComicInfo/>")
        );
        string finalTarget = Path.Combine(_workDir, "final.cbz");
        string firstOutput = Path.Combine(_workDir, "run1.cbz");
        string secondOutput = Path.Combine(_workDir, "run2.cbz");
        PageUpscaleSpoolContext context = CreateContext("chapter-101", source, finalTarget);

        UpscalerConfig config = CreateConfig();
        var (engine1, _) = CreateEngine(config, tilerFault: call =>
            call == 2 ? new IOException("simulated transient failure") : null
        );
        await Assert.ThrowsAsync<IOException>(() =>
            engine1.UpscaleCbzAsync(
                source,
                firstOutput,
                2,
                CompressionFormat.Webp,
                80,
                null,
                context,
                TestContext.Current.CancellationToken
            )
        );

        Assert.Equal(2, engine1.TilerCalls);
        Assert.False(File.Exists(firstOutput));
        string taskDir = Path.Combine(_spoolDir, "k-chapter-101");
        string firstAttempt = Assert.Single(Directory.GetDirectories(taskDir, "attempt-*"));
        Assert.Equal("Interrupted", ReadState(firstAttempt));

        // A second engine (a restarted process) creates a fresh store, adopts the on-disk attempt
        // and reuses page 0. The output path differs per run; the context DestinationIdentity pins
        // the logical destination.
        var (engine2, _) = CreateEngine(config);
        await engine2.UpscaleCbzAsync(
            source,
            secondOutput,
            2,
            CompressionFormat.Webp,
            80,
            null,
            context,
            TestContext.Current.CancellationToken
        );

        Assert.Equal(2, engine2.TilerCalls);
        Assert.True(File.Exists(secondOutput));
        Assert.Single(Directory.GetDirectories(taskDir, "attempt-*"));
        Assert.Equal("Published", ReadState(firstAttempt));
        Assert.Empty(Directory.EnumerateFiles(_workDir, "*.tmp"));

        using ZipArchive archive = ZipFile.OpenRead(secondOutput);
        List<string> names = archive
            .Entries.Where(entry => entry.Name.Length > 0)
            .Select(entry => entry.FullName)
            .ToList();
        Assert.Equal(["ComicInfo.xml", "1.webp", "2.webp", "10.webp"], names);
        (int Width, int Height)[] sizes = archive
            .Entries.Where(entry => entry.Name.EndsWith(".webp", StringComparison.Ordinal))
            .Select(ReadEntrySize)
            .ToArray();
        Assert.Equal(new (int Width, int Height)[] { (40, 60), (48, 64), (56, 72) }, sizes);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task UpscaleCbzAsync_CancellationAfterFirstPage_PreservesResumableSpool()
    {
        string source = CreateImageCbz(
            "cancel.cbz",
            ("1.png", 20, 30),
            ("2.png", 24, 32),
            ("3.png", 28, 36)
        );
        string finalTarget = Path.Combine(_workDir, "cancel-final.cbz");
        string firstOutput = Path.Combine(_workDir, "cancel-run1.cbz");
        string secondOutput = Path.Combine(_workDir, "cancel-run2.cbz");
        PageUpscaleSpoolContext context = CreateContext("chapter-102", source, finalTarget);
        UpscalerConfig config = CreateConfig();

        using var cts = new CancellationTokenSource();
        var (engine1, _) = CreateEngine(config);
        var cancelAfterFirstCommit = new InlineProgress<UpscaleProgress>(p =>
        {
            if (
                p.Current == 1
                && p.StatusMessage?.StartsWith("Upscaled ", StringComparison.Ordinal) == true
            )
            {
                cts.Cancel();
            }
        });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            engine1.UpscaleCbzAsync(
                source,
                firstOutput,
                2,
                CompressionFormat.Webp,
                80,
                cancelAfterFirstCommit,
                context,
                cts.Token
            )
        );

        Assert.False(File.Exists(firstOutput));
        string taskDir = Path.Combine(_spoolDir, "k-chapter-102");
        string attemptDir = Assert.Single(Directory.GetDirectories(taskDir, "attempt-*"));
        Assert.Equal("Interrupted", ReadState(attemptDir));

        var (engine2, _) = CreateEngine(config);
        await engine2.UpscaleCbzAsync(
            source,
            secondOutput,
            2,
            CompressionFormat.Webp,
            80,
            null,
            context,
            TestContext.Current.CancellationToken
        );

        // Page 0 was committed before cancellation; only pages 1 and 2 run on the retry.
        Assert.Equal(2, engine2.TilerCalls);
        Assert.Equal("Published", ReadState(attemptDir));
        using ZipArchive archive = ZipFile.OpenRead(secondOutput);
        Assert.Equal(
            ["1.webp", "2.webp", "3.webp"],
            archive
                .Entries.Where(entry => entry.Name.Length > 0)
                .Select(entry => entry.FullName)
                .ToArray()
        );
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task UpscaleCbzWithMetadataAsync_FreshRun_ReturnsSortedPerPageMetadataWithPreprocessingFields()
    {
        // A fresh whole-chapter run reports one metadata entry per page, sorted by page index.
        // Pages whose preprocessing metadata the caller supplied carry its decisions; a page
        // without one falls back to the engine's own decode and keeps the decision fields null —
        // and neither neighbour's decisions bleed into it.
        string source = CreateColourImageCbz(
            "meta.cbz",
            ("1.png", 20, 30),
            ("2.png", 24, 32),
            ("3.png", 28, 36)
        );
        string output = Path.Combine(_workDir, "meta-out.cbz");
        PageUpscaleSpoolContext context = new(
            "chapter-201",
            Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(source))),
            Path.Combine(_workDir, "meta-final.cbz"),
            PipelineFingerprint: null,
            SourcePath: source,
            PageMetadata: new Dictionary<string, PreprocessedPageMetadata>
            {
                ["1.png"] = new(
                    EntryName: "1.png",
                    Width: 20,
                    Height: 30,
                    IsGrayscale: null,
                    OriginalWidth: 40,
                    OriginalHeight: 60,
                    MaxDimension: 800,
                    MaxDimensionSelected: true,
                    MaxDimensionApplied: true,
                    SmartDownscaleFactor: 0.5
                ),
                ["3.png"] = new(
                    EntryName: "3.png",
                    Width: 28,
                    Height: 36,
                    IsGrayscale: null,
                    OriginalWidth: 56,
                    OriginalHeight: 72,
                    MaxDimension: 1200,
                    MaxDimensionSelected: true,
                    MaxDimensionApplied: false,
                    SmartDownscaleFactor: null
                ),
            }
        );

        UpscalerConfig config = CreateConfig();
        var (engine, _) = CreateEngine(config);
        IReadOnlyList<PageUpscaleMetadata>? pages = await engine.UpscaleCbzWithMetadataAsync(
            source,
            output,
            2,
            CompressionFormat.Webp,
            80,
            null,
            context,
            TestContext.Current.CancellationToken
        );

        Assert.NotNull(pages);
        Assert.Equal(3, pages.Count);
        Assert.Equal([0, 1, 2], pages.Select(page => page.PageIndex).ToArray());
        foreach (PageUpscaleMetadata page in pages)
        {
            Assert.Equal("tiny-upscaler.onnx", page.ModelFileName);
            Assert.Equal(EngineIdentity.BuildVersion(), page.UpscalerVersion);
            Assert.Equal(UpscaleExecutionSide.Unknown, page.ExecutionSide);
            Assert.Equal(ScaleFactor.TwoX, page.ScaleFactor);
            Assert.False(page.IsGrayscale);
            Assert.NotNull(page.UpscaledAtUtc);
            // The encoding snapshot is the run's own: the format/quality arguments the chapter
            // was rewritten with.
            Assert.Equal(CompressionFormat.Webp, page.CompressionFormat);
            Assert.Equal(80, page.Quality);
        }

        // The whole-CBZ path knows the archive context the engine's record cannot: each page's
        // identity is the source entry it came from and the output entry it became (the entry's
        // stem with the target extension). The preprocessing records here carry no original-entry
        // name, so the descriptor's source name is the fallback for every page.
        Assert.Equal("1.png", pages[0].SourceEntryName);
        Assert.Equal("1.webp", pages[0].OutputEntryName);
        Assert.Equal("2.png", pages[1].SourceEntryName);
        Assert.Equal("2.webp", pages[1].OutputEntryName);
        Assert.Equal("3.png", pages[2].SourceEntryName);
        Assert.Equal("3.webp", pages[2].OutputEntryName);

        // Page 0 carried preprocessing metadata: the engine copied its decisions.
        Assert.Equal(40, pages[0].OriginalWidth);
        Assert.Equal(60, pages[0].OriginalHeight);
        Assert.Equal(20, pages[0].PreprocessedWidth);
        Assert.Equal(30, pages[0].PreprocessedHeight);
        Assert.Equal(40, pages[0].UpscaledWidth);
        Assert.Equal(60, pages[0].UpscaledHeight);
        Assert.Equal(800, pages[0].MaxDimension);
        Assert.Equal(true, pages[0].MaxDimensionSelected);
        Assert.Equal(true, pages[0].MaxDimensionApplied);
        Assert.Equal(0.5, pages[0].SmartDownscaleFactor);

        // Page 1 carried none: the engine's own decode is the source for its dimensions and the
        // preprocessing decisions stay null.
        Assert.Equal(24, pages[1].OriginalWidth);
        Assert.Equal(32, pages[1].OriginalHeight);
        Assert.Equal(24, pages[1].PreprocessedWidth);
        Assert.Equal(32, pages[1].PreprocessedHeight);
        Assert.Equal(48, pages[1].UpscaledWidth);
        Assert.Equal(64, pages[1].UpscaledHeight);
        Assert.Null(pages[1].MaxDimension);
        Assert.Null(pages[1].MaxDimensionSelected);
        Assert.Null(pages[1].MaxDimensionApplied);
        Assert.Null(pages[1].SmartDownscaleFactor);

        // Page 2 carried different preprocessing: its own decisions, not page 0's.
        Assert.Equal(56, pages[2].OriginalWidth);
        Assert.Equal(72, pages[2].OriginalHeight);
        Assert.Equal(28, pages[2].PreprocessedWidth);
        Assert.Equal(36, pages[2].PreprocessedHeight);
        Assert.Equal(56, pages[2].UpscaledWidth);
        Assert.Equal(72, pages[2].UpscaledHeight);
        Assert.Equal(1200, pages[2].MaxDimension);
        Assert.Equal(true, pages[2].MaxDimensionSelected);
        Assert.Equal(false, pages[2].MaxDimensionApplied);
        Assert.Null(pages[2].SmartDownscaleFactor);

        Assert.True(File.Exists(output));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task UpscaleCbzWithMetadataAsync_AdoptedPage_RestoresJournalMetadata()
    {
        // An interrupted run journals page 0's metadata with the page. The retry adopts page 0
        // instead of re-running it, and the metadata it reports for that page must be the
        // journaled one — page 0's original inference timestamp included, not a fresh one.
        string source = CreateImageCbz(
            "meta-adopt.cbz",
            ("1.png", 20, 30),
            ("2.png", 24, 32),
            ("3.png", 28, 36)
        );
        string finalTarget = Path.Combine(_workDir, "meta-adopt-final.cbz");
        string firstOutput = Path.Combine(_workDir, "meta-adopt-run1.cbz");
        string secondOutput = Path.Combine(_workDir, "meta-adopt-run2.cbz");
        PageUpscaleSpoolContext context = CreateContext("chapter-202", source, finalTarget);
        UpscalerConfig config = CreateConfig();

        using var cts = new CancellationTokenSource();
        var (engine1, _) = CreateEngine(config);
        var cancelAfterFirstCommit = new InlineProgress<UpscaleProgress>(p =>
        {
            if (
                p.Current == 1
                && p.StatusMessage?.StartsWith("Upscaled ", StringComparison.Ordinal) == true
            )
            {
                cts.Cancel();
            }
        });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            engine1.UpscaleCbzWithMetadataAsync(
                source,
                firstOutput,
                2,
                CompressionFormat.Webp,
                80,
                cancelAfterFirstCommit,
                context,
                cts.Token
            )
        );

        string taskDir = Path.Combine(_spoolDir, "k-chapter-202");
        string attemptDir = Assert.Single(Directory.GetDirectories(taskDir, "attempt-*"));
        string journalLine = Assert.Single(
            File.ReadAllLines(Path.Combine(attemptDir, "journal.jsonl"))
        );
        PageSpoolJournal journaled = JsonSerializer.Deserialize(
            journalLine,
            PageSpoolJsonContext.Default.PageSpoolJournal
        )!;
        Assert.Equal(0, journaled.Index);
        Assert.NotNull(journaled.PageUpscaleMetadata);
        PageUpscaleMetadata expected = PageUpscaleMetadataJsonMapping.FromJson(
            journaled.PageUpscaleMetadata!
        );

        var (engine2, _) = CreateEngine(config);
        IReadOnlyList<PageUpscaleMetadata>? pages = await engine2.UpscaleCbzWithMetadataAsync(
            source,
            secondOutput,
            2,
            CompressionFormat.Webp,
            80,
            null,
            context,
            TestContext.Current.CancellationToken
        );

        Assert.NotNull(pages);
        Assert.Equal(3, pages.Count);
        // Only pages 1 and 2 ran on the retry: page 0 was adopted from the journal.
        Assert.Equal(2, engine2.TilerCalls);
        Assert.Equal(expected, pages[0]);
        // The adopted record already carried its identity and encoding snapshot from the run that
        // journaled it (the stamp happens before the journal commit), so completion keeps them —
        // the whole-record equality above pins that, these name the fields explicitly.
        Assert.Equal("1.png", pages[0].SourceEntryName);
        Assert.Equal("1.webp", pages[0].OutputEntryName);
        Assert.Equal(CompressionFormat.Webp, pages[0].CompressionFormat);
        Assert.Equal(80, pages[0].Quality);
        Assert.Equal("tiny-upscaler.onnx", pages[1].ModelFileName);
        Assert.Equal("tiny-upscaler.onnx", pages[2].ModelFileName);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task UpscaleCbzWithMetadataAsync_AdoptedPageWithoutJournalMetadata_ReturnsDegradedEntry()
    {
        // A spool committed before per-page metadata existed journals no metadata with its pages.
        // Adopting such an attempt must still describe every page of the chapter: the adopted page
        // gets a degraded entry (page index, this run's scale, the descriptor's entry names and
        // this run's encoding snapshot) rather than being left out or described with facts nobody
        // recorded.
        string source = CreateImageCbz(
            "meta-degraded.cbz",
            ("1.png", 20, 30),
            ("2.png", 24, 32),
            ("3.png", 28, 36)
        );
        string finalTarget = Path.Combine(_workDir, "meta-degraded-final.cbz");
        string firstOutput = Path.Combine(_workDir, "meta-degraded-run1.cbz");
        string secondOutput = Path.Combine(_workDir, "meta-degraded-run2.cbz");
        PageUpscaleSpoolContext context = CreateContext("chapter-203", source, finalTarget);
        UpscalerConfig config = CreateConfig();

        using var cts = new CancellationTokenSource();
        var (engine1, _) = CreateEngine(config);
        var cancelAfterFirstCommit = new InlineProgress<UpscaleProgress>(p =>
        {
            if (
                p.Current == 1
                && p.StatusMessage?.StartsWith("Upscaled ", StringComparison.Ordinal) == true
            )
            {
                cts.Cancel();
            }
        });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            engine1.UpscaleCbzWithMetadataAsync(
                source,
                firstOutput,
                2,
                CompressionFormat.Webp,
                80,
                cancelAfterFirstCommit,
                context,
                cts.Token
            )
        );

        // Rewrite page 0's journal record the way a pre-metadata build would have written it: the
        // same length/hash fields, no metadata property. The page file is untouched, so validation
        // still accepts it — but there is no metadata to restore.
        string taskDir = Path.Combine(_spoolDir, "k-chapter-203");
        string attemptDir = Assert.Single(Directory.GetDirectories(taskDir, "attempt-*"));
        string journalPath = Path.Combine(attemptDir, "journal.jsonl");
        PageSpoolJournal journaled = JsonSerializer.Deserialize(
            Assert.Single(File.ReadAllLines(journalPath)),
            PageSpoolJsonContext.Default.PageSpoolJournal
        )!;
        Assert.NotNull(journaled.PageUpscaleMetadata);
        File.WriteAllText(
            journalPath,
            JsonSerializer.Serialize(
                journaled with
                {
                    PageUpscaleMetadata = null,
                },
                PageSpoolJsonContext.Default.PageSpoolJournal
            ) + "\n"
        );

        var (engine2, _) = CreateEngine(config);
        IReadOnlyList<PageUpscaleMetadata>? pages = await engine2.UpscaleCbzWithMetadataAsync(
            source,
            secondOutput,
            2,
            CompressionFormat.Webp,
            80,
            null,
            context,
            TestContext.Current.CancellationToken
        );

        Assert.NotNull(pages);
        Assert.Equal(3, pages.Count);
        // Only pages 1 and 2 ran on the retry: page 0 was adopted from the journal.
        Assert.Equal(2, engine2.TilerCalls);

        PageUpscaleMetadata degraded = pages[0];
        Assert.Equal(0, degraded.PageIndex);
        Assert.Equal(ScaleFactor.TwoX, degraded.ScaleFactor);
        Assert.Equal(UpscaleModel.Unknown, degraded.Model);
        Assert.Null(degraded.ModelFileName);
        Assert.Null(degraded.UpscalerVersion);
        Assert.Equal(UpscaleExecutionSide.Unknown, degraded.ExecutionSide);
        Assert.Null(degraded.UpscaledAtUtc);
        Assert.Null(degraded.OriginalWidth);
        Assert.Null(degraded.OriginalHeight);
        Assert.Null(degraded.PreprocessedWidth);
        Assert.Null(degraded.PreprocessedHeight);
        Assert.Null(degraded.UpscaledWidth);
        Assert.Null(degraded.UpscaledHeight);
        Assert.Null(degraded.MaxDimension);
        Assert.Null(degraded.MaxDimensionSelected);
        Assert.Null(degraded.MaxDimensionApplied);
        Assert.Null(degraded.SmartDownscaleFactor);
        Assert.Null(degraded.IsGrayscale);

        // The fallback is completed with the facts only this run knows: the descriptor's entry
        // names and the attempt's encoding snapshot — the run that adopts the page pins the
        // format/quality it would have encoded with.
        Assert.Equal("1.png", degraded.SourceEntryName);
        Assert.Equal("1.webp", degraded.OutputEntryName);
        Assert.Equal(CompressionFormat.Webp, degraded.CompressionFormat);
        Assert.Equal(80, degraded.Quality);

        // The pages this run actually encoded are described in full.
        Assert.Equal("tiny-upscaler.onnx", pages[1].ModelFileName);
        Assert.Equal("tiny-upscaler.onnx", pages[2].ModelFileName);
        Assert.NotNull(pages[1].UpscaledAtUtc);
        Assert.NotNull(pages[2].UpscaledAtUtc);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task UpscaleCbzAsync_TamperedCommittedPageAndPartialJournal_IsReEncoded()
    {
        string source = CreateImageCbz("tamper.cbz", ("1.png", 20, 30), ("2.png", 24, 32));
        string finalTarget = Path.Combine(_workDir, "tamper-final.cbz");
        string firstOutput = Path.Combine(_workDir, "tamper-run1.cbz");
        string secondOutput = Path.Combine(_workDir, "tamper-run2.cbz");
        PageUpscaleSpoolContext context = CreateContext("chapter-103", source, finalTarget);
        UpscalerConfig config = CreateConfig();

        var (engine1, _) = CreateEngine(config, tilerFault: call =>
            call == 2 ? new IOException("interrupt") : null
        );
        await Assert.ThrowsAsync<IOException>(() =>
            engine1.UpscaleCbzAsync(
                source,
                firstOutput,
                2,
                CompressionFormat.Webp,
                80,
                null,
                context,
                TestContext.Current.CancellationToken
            )
        );

        string taskDir = Path.Combine(_spoolDir, "k-chapter-103");
        string attemptDir = Assert.Single(Directory.GetDirectories(taskDir, "attempt-*"));
        string page0 = Path.Combine(attemptDir, "pages", "page_00000000.bin");
        Assert.True(File.Exists(page0));
        // Corrupt the page bytes (length and hash no longer match the journal) and leave a torn
        // trailing journal record, as a crash during append would.
        File.WriteAllBytes(page0, [1, 2, 3]);
        File.AppendAllText(
            Path.Combine(attemptDir, "journal.jsonl"),
            "{\"index\":0",
            Encoding.UTF8
        );

        var (engine2, _) = CreateEngine(config);
        await engine2.UpscaleCbzAsync(
            source,
            secondOutput,
            2,
            CompressionFormat.Webp,
            80,
            null,
            context,
            TestContext.Current.CancellationToken
        );

        // Page 0 was not trusted; both pages were encoded on the retry.
        Assert.Equal(2, engine2.TilerCalls);
        Assert.Equal("Published", ReadState(attemptDir));
        using ZipArchive archive = ZipFile.OpenRead(secondOutput);
        Assert.Equal(
            ["1.webp", "2.webp"],
            archive
                .Entries.Where(entry => entry.Name.Length > 0)
                .Select(entry => entry.FullName)
                .ToArray()
        );
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task UpscaleCbzAsync_CrashBetweenMoveAndJournal_DoesNotTrustThePageFile()
    {
        string source = CreateImageCbz("crash.cbz", ("1.png", 20, 30), ("2.png", 24, 32));
        string finalTarget = Path.Combine(_workDir, "crash-final.cbz");
        string firstOutput = Path.Combine(_workDir, "crash-run1.cbz");
        string secondOutput = Path.Combine(_workDir, "crash-run2.cbz");
        PageUpscaleSpoolContext context = CreateContext("chapter-104", source, finalTarget);
        UpscalerConfig config = CreateConfig();

        var (engine1, _) = CreateEngine(config, tilerFault: call =>
            call == 2 ? new IOException("interrupt") : null
        );
        await Assert.ThrowsAsync<IOException>(() =>
            engine1.UpscaleCbzAsync(
                source,
                firstOutput,
                2,
                CompressionFormat.Webp,
                80,
                null,
                context,
                TestContext.Current.CancellationToken
            )
        );

        string taskDir = Path.Combine(_spoolDir, "k-chapter-104");
        string attemptDir = Assert.Single(Directory.GetDirectories(taskDir, "attempt-*"));
        Assert.True(File.Exists(Path.Combine(attemptDir, "pages", "page_00000000.bin")));
        // Move happened, journal append did not.
        File.Delete(Path.Combine(attemptDir, "journal.jsonl"));

        var (engine2, _) = CreateEngine(config);
        await engine2.UpscaleCbzAsync(
            source,
            secondOutput,
            2,
            CompressionFormat.Webp,
            80,
            null,
            context,
            TestContext.Current.CancellationToken
        );

        Assert.Equal(2, engine2.TilerCalls);
        Assert.Equal("Published", ReadState(attemptDir));
        using ZipArchive archive = ZipFile.OpenRead(secondOutput);
        Assert.Equal(2, archive.Entries.Count(entry => entry.Name.Length > 0));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task UpscaleCbzAsync_SourceFingerprintChange_StartsFreshAttemptAndAbandonsOld()
    {
        string source = CreateImageCbz(
            "source-mismatch.cbz",
            ("1.png", 20, 30),
            ("2.png", 24, 32),
            ("3.png", 28, 36)
        );
        string finalTarget = Path.Combine(_workDir, "source-mismatch-final.cbz");
        string firstOutput = Path.Combine(_workDir, "source-mismatch-run1.cbz");
        string secondOutput = Path.Combine(_workDir, "source-mismatch-run2.cbz");
        PageUpscaleSpoolContext firstContext = CreateContext("chapter-105", source, finalTarget);
        UpscalerConfig config = CreateConfig();

        var (engine1, _) = CreateEngine(config, tilerFault: call =>
            call == 2 ? new IOException("interrupt") : null
        );
        await Assert.ThrowsAsync<IOException>(() =>
            engine1.UpscaleCbzAsync(
                source,
                firstOutput,
                2,
                CompressionFormat.Webp,
                80,
                null,
                firstContext,
                TestContext.Current.CancellationToken
            )
        );

        PageUpscaleSpoolContext changedContext = firstContext with
        {
            SourceFingerprint = new string('a', 64),
        };
        var (engine2, _) = CreateEngine(config);
        await engine2.UpscaleCbzAsync(
            source,
            secondOutput,
            2,
            CompressionFormat.Webp,
            80,
            null,
            changedContext,
            TestContext.Current.CancellationToken
        );

        Assert.Equal(3, engine2.TilerCalls);
        string taskDir = Path.Combine(_spoolDir, "k-chapter-105");
        string[] attempts = Directory.GetDirectories(taskDir, "attempt-*");
        Assert.Equal(2, attempts.Length);
        Assert.Single(attempts, attempt => ReadState(attempt) == "Abandoned");
        Assert.Single(attempts, attempt => ReadState(attempt) == "Published");
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task UpscaleCbzAsync_PipelineFingerprintChange_StartsFreshAttemptAndAbandonsOld()
    {
        string source = CreateImageCbz(
            "pipeline-mismatch.cbz",
            ("1.png", 20, 30),
            ("2.png", 24, 32),
            ("3.png", 28, 36)
        );
        string finalTarget = Path.Combine(_workDir, "pipeline-mismatch-final.cbz");
        string firstOutput = Path.Combine(_workDir, "pipeline-mismatch-run1.cbz");
        string secondOutput = Path.Combine(_workDir, "pipeline-mismatch-run2.cbz");
        PageUpscaleSpoolContext baseContext = CreateContext("chapter-106", source, finalTarget);
        PageUpscaleSpoolContext firstContext = baseContext with
        {
            PipelineFingerprint = "pipeline-a",
        };
        PageUpscaleSpoolContext secondContext = baseContext with
        {
            PipelineFingerprint = "pipeline-b",
        };
        UpscalerConfig config = CreateConfig();

        var (engine1, _) = CreateEngine(config, tilerFault: call =>
            call == 2 ? new IOException("interrupt") : null
        );
        await Assert.ThrowsAsync<IOException>(() =>
            engine1.UpscaleCbzAsync(
                source,
                firstOutput,
                2,
                CompressionFormat.Webp,
                80,
                null,
                firstContext,
                TestContext.Current.CancellationToken
            )
        );

        var (engine2, _) = CreateEngine(config);
        await engine2.UpscaleCbzAsync(
            source,
            secondOutput,
            2,
            CompressionFormat.Webp,
            80,
            null,
            secondContext,
            TestContext.Current.CancellationToken
        );

        Assert.Equal(3, engine2.TilerCalls);
        string taskDir = Path.Combine(_spoolDir, "k-chapter-106");
        string[] attempts = Directory.GetDirectories(taskDir, "attempt-*");
        Assert.Equal(2, attempts.Length);
        Assert.Single(attempts, attempt => ReadState(attempt) == "Abandoned");
        Assert.Single(attempts, attempt => ReadState(attempt) == "Published");
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task UpscaleCbzAsync_OutputFormatChange_StartsFreshAttempt()
    {
        string source = CreateImageCbz(
            "format-mismatch.cbz",
            ("1.png", 20, 30),
            ("2.png", 24, 32),
            ("3.png", 28, 36)
        );
        string finalTarget = Path.Combine(_workDir, "format-mismatch-final.cbz");
        string firstOutput = Path.Combine(_workDir, "format-mismatch-run1.cbz");
        string secondOutput = Path.Combine(_workDir, "format-mismatch-run2.cbz");
        PageUpscaleSpoolContext context = CreateContext("chapter-107", source, finalTarget);
        UpscalerConfig config = CreateConfig();

        var (engine1, _) = CreateEngine(config, tilerFault: call =>
            call == 2 ? new IOException("interrupt") : null
        );
        await Assert.ThrowsAsync<IOException>(() =>
            engine1.UpscaleCbzAsync(
                source,
                firstOutput,
                2,
                CompressionFormat.Webp,
                80,
                null,
                context,
                TestContext.Current.CancellationToken
            )
        );

        var (engine2, _) = CreateEngine(config);
        await engine2.UpscaleCbzAsync(
            source,
            secondOutput,
            2,
            CompressionFormat.Png,
            80,
            null,
            context,
            TestContext.Current.CancellationToken
        );

        Assert.Equal(3, engine2.TilerCalls);
        string taskDir = Path.Combine(_spoolDir, "k-chapter-107");
        string[] attempts = Directory.GetDirectories(taskDir, "attempt-*");
        Assert.Equal(2, attempts.Length);
        Assert.Single(attempts, attempt => ReadState(attempt) == "Abandoned");
        Assert.Single(attempts, attempt => ReadState(attempt) == "Published");
        using ZipArchive archive = ZipFile.OpenRead(secondOutput);
        Assert.All(archive.Entries.Where(entry => entry.Name.Length > 0), entry =>
            Assert.EndsWith(".png", entry.FullName, StringComparison.Ordinal)
        );
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task UpscaleCbzAsync_EncoderOrTileConfigChange_StartsFreshAttempt()
    {
        string source = CreateImageCbz(
            "config-mismatch.cbz",
            ("1.png", 20, 30),
            ("2.png", 24, 32),
            ("3.png", 28, 36)
        );
        string finalTarget = Path.Combine(_workDir, "config-mismatch-final.cbz");
        string firstOutput = Path.Combine(_workDir, "config-mismatch-run1.cbz");
        string secondOutput = Path.Combine(_workDir, "config-mismatch-run2.cbz");
        PageUpscaleSpoolContext context = CreateContext("chapter-108", source, finalTarget);
        UpscalerConfig firstConfig = CreateConfig();
        UpscalerConfig secondConfig = CreateConfig();
        secondConfig.AvifEncoder = AvifEncoder.NetVips;
        secondConfig.TileSize = 512;

        var (engine1, _) = CreateEngine(firstConfig, tilerFault: call =>
            call == 2 ? new IOException("interrupt") : null
        );
        await Assert.ThrowsAsync<IOException>(() =>
            engine1.UpscaleCbzAsync(
                source,
                firstOutput,
                2,
                CompressionFormat.Webp,
                80,
                null,
                context,
                TestContext.Current.CancellationToken
            )
        );

        var (engine2, _) = CreateEngine(secondConfig);
        await engine2.UpscaleCbzAsync(
            source,
            secondOutput,
            2,
            CompressionFormat.Webp,
            80,
            null,
            context,
            TestContext.Current.CancellationToken
        );

        Assert.Equal(3, engine2.TilerCalls);
        string taskDir = Path.Combine(_spoolDir, "k-chapter-108");
        string[] attempts = Directory.GetDirectories(taskDir, "attempt-*");
        Assert.Equal(2, attempts.Length);
        Assert.Single(attempts, attempt => ReadState(attempt) == "Abandoned");
        Assert.Single(attempts, attempt => ReadState(attempt) == "Published");
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task UpscaleCbzAsync_AvifEncoderChange_StartsFreshAttempt()
    {
        string source = CreateImageCbz(
            "avif-encoder-mismatch.cbz",
            ("1.png", 20, 30),
            ("2.png", 24, 32),
            ("3.png", 28, 36)
        );
        string finalTarget = Path.Combine(_workDir, "avif-encoder-mismatch-final.cbz");
        string firstOutput = Path.Combine(_workDir, "avif-encoder-mismatch-run1.cbz");
        string secondOutput = Path.Combine(_workDir, "avif-encoder-mismatch-run2.cbz");
        PageUpscaleSpoolContext context = CreateContext("chapter-112", source, finalTarget);
        UpscalerConfig firstConfig = CreateConfig();
        UpscalerConfig secondConfig = CreateConfig();
        secondConfig.AvifEncoder = AvifEncoder.NetVips;

        var (engine1, _) = CreateEngine(firstConfig, tilerFault: call =>
            call == 2 ? new IOException("interrupt") : null
        );
        await Assert.ThrowsAsync<IOException>(() =>
            engine1.UpscaleCbzAsync(
                source,
                firstOutput,
                2,
                CompressionFormat.Webp,
                80,
                null,
                context,
                TestContext.Current.CancellationToken
            )
        );

        var (engine2, _) = CreateEngine(secondConfig);
        await engine2.UpscaleCbzAsync(
            source,
            secondOutput,
            2,
            CompressionFormat.Webp,
            80,
            null,
            context,
            TestContext.Current.CancellationToken
        );

        Assert.Equal(3, engine2.TilerCalls);
        string taskDir = Path.Combine(_spoolDir, "k-chapter-112");
        string[] attempts = Directory.GetDirectories(taskDir, "attempt-*");
        Assert.Equal(2, attempts.Length);
        Assert.Single(attempts, attempt => ReadState(attempt) == "Abandoned");
        Assert.Single(attempts, attempt => ReadState(attempt) == "Published");
        string abandonedDir = attempts.Single(attempt => ReadState(attempt) == "Abandoned");
        string publishedDir = attempts.Single(attempt => ReadState(attempt) == "Published");
        string firstIdentity = EngineIdentity.ForUpscaler(firstConfig, GpuBackend.CPU);
        string secondIdentity = EngineIdentity.ForUpscaler(secondConfig, GpuBackend.CPU);
        Assert.NotEqual(firstIdentity, secondIdentity);
        Assert.Equal(firstIdentity, ReadManifest(abandonedDir).EngineIdentity);
        Assert.Equal(secondIdentity, ReadManifest(publishedDir).EngineIdentity);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task UpscaleCbzAsync_AvifGpuChromaChange_StartsFreshAttempt()
    {
        string source = CreateImageCbz(
            "avif-chroma-mismatch.cbz",
            ("1.png", 20, 30),
            ("2.png", 24, 32),
            ("3.png", 28, 36)
        );
        string finalTarget = Path.Combine(_workDir, "avif-chroma-mismatch-final.cbz");
        string firstOutput = Path.Combine(_workDir, "avif-chroma-mismatch-run1.cbz");
        string secondOutput = Path.Combine(_workDir, "avif-chroma-mismatch-run2.cbz");
        PageUpscaleSpoolContext context = CreateContext("chapter-113", source, finalTarget);
        UpscalerConfig firstConfig = CreateConfig();
        UpscalerConfig secondConfig = CreateConfig();
        secondConfig.AvifGpuChroma = AvifGpuChroma.Yuv420;

        var (engine1, _) = CreateEngine(firstConfig, tilerFault: call =>
            call == 2 ? new IOException("interrupt") : null
        );
        await Assert.ThrowsAsync<IOException>(() =>
            engine1.UpscaleCbzAsync(
                source,
                firstOutput,
                2,
                CompressionFormat.Webp,
                80,
                null,
                context,
                TestContext.Current.CancellationToken
            )
        );

        var (engine2, _) = CreateEngine(secondConfig);
        await engine2.UpscaleCbzAsync(
            source,
            secondOutput,
            2,
            CompressionFormat.Webp,
            80,
            null,
            context,
            TestContext.Current.CancellationToken
        );

        Assert.Equal(3, engine2.TilerCalls);
        string taskDir = Path.Combine(_spoolDir, "k-chapter-113");
        string[] attempts = Directory.GetDirectories(taskDir, "attempt-*");
        Assert.Equal(2, attempts.Length);
        Assert.Single(attempts, attempt => ReadState(attempt) == "Abandoned");
        Assert.Single(attempts, attempt => ReadState(attempt) == "Published");
        string abandonedDir = attempts.Single(attempt => ReadState(attempt) == "Abandoned");
        string publishedDir = attempts.Single(attempt => ReadState(attempt) == "Published");
        string firstIdentity = EngineIdentity.ForUpscaler(firstConfig, GpuBackend.CPU);
        string secondIdentity = EngineIdentity.ForUpscaler(secondConfig, GpuBackend.CPU);
        Assert.NotEqual(firstIdentity, secondIdentity);
        Assert.Equal(firstIdentity, ReadManifest(abandonedDir).EngineIdentity);
        Assert.Equal(secondIdentity, ReadManifest(publishedDir).EngineIdentity);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task UpscaleCbzAsync_GroupingSettingsChange_StillAdoptsAttempt()
    {
        // PageGrouping and PreloadSessions are output-neutral scheduling settings and must not make
        // the pipeline fingerprint differ, or a retry configured slightly differently would lose
        // every committed page.
        string source = CreateImageCbz(
            "grouping.cbz",
            ("1.png", 20, 30),
            ("2.png", 24, 32),
            ("3.png", 28, 36)
        );
        string finalTarget = Path.Combine(_workDir, "grouping-final.cbz");
        string firstOutput = Path.Combine(_workDir, "grouping-run1.cbz");
        string secondOutput = Path.Combine(_workDir, "grouping-run2.cbz");
        PageUpscaleSpoolContext context = CreateContext("chapter-109", source, finalTarget);
        UpscalerConfig firstConfig = CreateConfig();
        firstConfig.PageGrouping = true;
        firstConfig.PreloadSessions = false;
        UpscalerConfig secondConfig = CreateConfig();
        secondConfig.PageGrouping = false;
        secondConfig.PreloadSessions = true;

        var (engine1, _) = CreateEngine(firstConfig, tilerFault: call =>
            call == 2 ? new IOException("interrupt") : null
        );
        await Assert.ThrowsAsync<IOException>(() =>
            engine1.UpscaleCbzAsync(
                source,
                firstOutput,
                2,
                CompressionFormat.Webp,
                80,
                null,
                context,
                TestContext.Current.CancellationToken
            )
        );

        var (engine2, _) = CreateEngine(secondConfig);
        await engine2.UpscaleCbzAsync(
            source,
            secondOutput,
            2,
            CompressionFormat.Webp,
            80,
            null,
            context,
            TestContext.Current.CancellationToken
        );

        Assert.Equal(2, engine2.TilerCalls);
        string taskDir = Path.Combine(_spoolDir, "k-chapter-109");
        string attemptDir = Assert.Single(Directory.GetDirectories(taskDir, "attempt-*"));
        Assert.Equal("Published", ReadState(attemptDir));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task UpscaleCbzAsync_OverSpoolBudget_MarksAttemptAbandonedAndPublishesNothing()
    {
        string source = CreateImageCbz("budget.cbz", ("1.png", 20, 30));
        string finalTarget = Path.Combine(_workDir, "budget-final.cbz");
        string output = Path.Combine(_workDir, "budget-out.cbz");
        PageUpscaleSpoolContext context = CreateContext("chapter-110", source, finalTarget);
        UpscalerConfig config = CreateConfig(maxSpoolBytesPerTask: "10");

        var (engine, _) = CreateEngine(config);
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            engine.UpscaleCbzAsync(
                source,
                output,
                2,
                CompressionFormat.Webp,
                80,
                null,
                context,
                TestContext.Current.CancellationToken
            )
        );

        Assert.Equal(1, engine.TilerCalls);
        Assert.False(File.Exists(output));
        Assert.Empty(Directory.EnumerateFiles(_workDir, "*.tmp"));
        string taskDir = Path.Combine(_spoolDir, "k-chapter-110");
        string attemptDir = Assert.Single(Directory.GetDirectories(taskDir, "attempt-*"));
        Assert.Equal("Abandoned", ReadState(attemptDir));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task UpscaleCbzAsync_SourceChangesMidRun_ThrowsRestartAndAbandonsAttempt()
    {
        string source = CreateImageCbz("changed.cbz", ("1.png", 20, 30), ("2.png", 24, 32));
        string finalTarget = Path.Combine(_workDir, "changed-final.cbz");
        string output = Path.Combine(_workDir, "changed-out.cbz");
        PageUpscaleSpoolContext context = CreateContext("chapter-111", source, finalTarget);
        UpscalerConfig config = CreateConfig();
        bool mutated = false;

        var (engine, _) = CreateEngine(config, onTilerCall: call =>
        {
            if (call == 1 && !mutated)
            {
                mutated = true;
                string replacement = CreateImageCbz(
                    "changed-replacement.cbz",
                    ("1.png", 20, 30),
                    ("2.png", 24, 32),
                    ("3.png", 28, 36)
                );
                File.Move(replacement, source, overwrite: true);
            }
        });

        PageStreamRestartException error = await Assert.ThrowsAsync<PageStreamRestartException>(
            () =>
                engine.UpscaleCbzAsync(
                    source,
                    output,
                    2,
                    CompressionFormat.Webp,
                    80,
                    null,
                    context,
                    TestContext.Current.CancellationToken
                )
        );

        Assert.True(error.ResetSpool);
        Assert.True(mutated);
        Assert.False(File.Exists(output));
        string taskDir = Path.Combine(_spoolDir, "k-chapter-111");
        string attemptDir = Assert.Single(Directory.GetDirectories(taskDir, "attempt-*"));
        Assert.Equal("Abandoned", ReadState(attemptDir));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task UpscaleCbzAsync_WithoutContext_DerivesStableFallbackKeyAndSourceHash()
    {
        string source = CreateImageCbz("fallback.cbz", ("1.png", 20, 30));
        string output = Path.Combine(_workDir, "fallback-out.cbz");

        UpscalerConfig config = CreateConfig();
        var (engine, _) = CreateEngine(config);
        await engine.UpscaleCbzAsync(
            source,
            output,
            2,
            CompressionFormat.Webp,
            80,
            null,
            TestContext.Current.CancellationToken
        );

        string expectedKey =
            "local-"
            + Convert.ToHexStringLower(
                SHA256.HashData(
                    Encoding.UTF8.GetBytes(
                        Path.GetFullPath(source) + "|" + Path.GetFullPath(output)
                    )
                )
            );
        string taskDir = Path.Combine(_spoolDir, "k-" + expectedKey);
        Assert.True(Directory.Exists(taskDir));
        string attemptDir = Assert.Single(Directory.GetDirectories(taskDir, "attempt-*"));
        PageSpoolManifest manifest = JsonSerializer.Deserialize<PageSpoolManifest>(
            File.ReadAllText(Path.Combine(attemptDir, "manifest.json"))
        )!;
        Assert.Equal(expectedKey, manifest.TaskKey);
        Assert.Equal(
            Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(source))),
            manifest.SourceFingerprint
        );
        Assert.Equal(Path.GetFullPath(output), manifest.DestinationIdentity);
        Assert.False(string.IsNullOrEmpty(manifest.PipelineFingerprint));
        Assert.False(string.IsNullOrEmpty(manifest.EngineIdentity));
        Assert.Equal(EngineIdentity.ForUpscaler(config, GpuBackend.CPU), manifest.EngineIdentity);
        Assert.Equal("Published", ReadState(attemptDir));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task RewriteCbzAsync_SpooledOutputArchiveNearCap_CountsPagesAndNonImageOnce()
    {
        string source = CreateImageCbzWithExtras(
            "archive-cap.cbz",
            [("1.png", 20, 30), ("2.png", 24, 32)],
            ("ComicInfo.xml", "<ComicInfo>" + new string('x', 8192) + "</ComicInfo>")
        );
        long sourceRawPageBytes;
        long nonImageBytes;
        using (ZipArchive sourceArchive = ZipFile.OpenRead(source))
        {
            sourceRawPageBytes = sourceArchive
                .Entries.Where(entry => entry.Name.EndsWith(".png", StringComparison.Ordinal))
                .Sum(entry => entry.Length);
            nonImageBytes = sourceArchive.GetEntry("ComicInfo.xml")!.Length;
        }

        UpscalerConfig config = CreateConfig();
        long probeMax = 64L * 1024 * 1024;
        string probeOutput = Path.Combine(_workDir, "archive-cap-probe.cbz");
        var (probeEngine, _) = CreateEngine(config);
        await probeEngine.RewriteCbzAsync(
            source,
            probeOutput,
            2,
            CompressionFormat.Webp,
            80,
            progress: null,
            maxEntryBytes: probeMax,
            maxArchiveBytes: probeMax,
            spoolContext: new PageUpscaleSpoolContext("chapter-cap-probe", "probe-fp", probeOutput),
            cancellationToken: TestContext.Current.CancellationToken
        );
        long outputPageBytes;
        using (ZipArchive probeArchive = ZipFile.OpenRead(probeOutput))
        {
            outputPageBytes = probeArchive
                .Entries.Where(entry => entry.Name.EndsWith(".webp", StringComparison.Ordinal))
                .Sum(entry => entry.Length);
        }

        long singleCountedTotal = outputPageBytes + nonImageBytes;
        Assert.True(outputPageBytes > 0);
        Assert.True(
            sourceRawPageBytes < singleCountedTotal - 1,
            "source extraction must pass so the output archive ceiling is what rejects the oversize case"
        );

        // A ceiling equal to rendered pages + non-image bytes must be accepted: charging the
        // committed page total again during assembly would exceed it.
        string acceptedOutput = Path.Combine(_workDir, "archive-cap-accepted.cbz");
        var (acceptedEngine, _) = CreateEngine(config);
        await acceptedEngine.RewriteCbzAsync(
            source,
            acceptedOutput,
            2,
            CompressionFormat.Webp,
            80,
            progress: null,
            maxEntryBytes: probeMax,
            maxArchiveBytes: singleCountedTotal,
            spoolContext: new PageUpscaleSpoolContext(
                "chapter-cap-accepted",
                "accepted-fp",
                acceptedOutput
            ),
            cancellationToken: TestContext.Current.CancellationToken
        );
        Assert.True(File.Exists(acceptedOutput));
        using (ZipArchive acceptedArchive = ZipFile.OpenRead(acceptedOutput))
        {
            Assert.Equal(3, acceptedArchive.Entries.Count(entry => entry.Name.Length > 0));
        }

        // One byte under the single-counted total is still rejected by the archive ceiling.
        string rejectedOutput = Path.Combine(_workDir, "archive-cap-rejected.cbz");
        var (rejectedEngine, _) = CreateEngine(config);
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            rejectedEngine.RewriteCbzAsync(
                source,
                rejectedOutput,
                2,
                CompressionFormat.Webp,
                80,
                progress: null,
                maxEntryBytes: probeMax,
                maxArchiveBytes: singleCountedTotal - 1,
                spoolContext: new PageUpscaleSpoolContext(
                    "chapter-cap-rejected",
                    "rejected-fp",
                    rejectedOutput
                ),
                cancellationToken: TestContext.Current.CancellationToken
            )
        );
        Assert.False(File.Exists(rejectedOutput));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task MangaJaNaiUpscaler_SpoolContextOverload_PassesContextToWorkerClientRequest()
    {
        string outputPath = Path.Combine(_workDir, "threaded.cbz");
        var workerClient = Substitute.For<IMangaJaNaiWorkerClient>();
        UpscaleJobRequest? capturedRequest = null;
        workerClient
            .RunJobAsync(
                Arg.Any<UpscaleJobRequest>(),
                Arg.Any<IProgress<UpscaleProgress>?>(),
                Arg.Any<CancellationToken>(),
                Arg.Any<TimeSpan?>()
            )
            .Returns(call =>
            {
                capturedRequest = call.Arg<UpscaleJobRequest>();
                return Task.FromResult(new UpscaleJobResult("id", "success", [], 1.0));
            });

        var config = new UpscalerConfig
        {
            ModelsDirectory = _modelsDir,
            UseCPU = true,
            ImageFormatConversionRules = [],
            EnableSmartDownscale = false,
        };
        var imageResize = Substitute.For<IImageResizeService>();
        imageResize
            .GetMaxPixelCountFromCbzAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(1_000_000L));
        var fileSystem = Substitute.For<IFileSystem>();
        var metadataHandling = Substitute.For<IMetadataHandlingService>();
        var jsonHandling = Substitute.For<IUpscalerJsonHandlingService>();
        var localizer = Substitute.For<IStringLocalizer<MangaJaNaiUpscaler>>();
        var upscaler = new MangaJaNaiUpscaler(
            workerClient,
            Substitute.For<IOnnxSessionFactory>(),
            NullLogger<MangaJaNaiUpscaler>.Instance,
            Options.Create(config),
            fileSystem,
            metadataHandling,
            jsonHandling,
            imageResize,
            localizer
        );

        Assert.IsAssignableFrom<ISpoolContextUpscaler>(upscaler);
        PageUpscaleSpoolContext context = new(
            "chapter-55",
            "source-fingerprint",
            DestinationIdentity: "/final/chapter.cbz"
        );
        using var preprocessed = new FakePreprocessedInput(
            Path.Combine(_workDir, "preprocessed.cbz")
        );
        var profile = new UpscalerProfile
        {
            Name = "Test",
            ScalingFactor = ScaleFactor.TwoX,
            CompressionFormat = CompressionFormat.Webp,
            Quality = 80,
        };

        await upscaler.UpscalePreprocessedAsync(
            preprocessed,
            outputPath,
            profile,
            null,
            context,
            TestContext.Current.CancellationToken
        );

        Assert.NotNull(capturedRequest);
        Assert.Same(context, capturedRequest!.SpoolContext);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task MangaJaNaiWorkerClient_RunJobAsync_PassesSpoolContextToEngineOverload()
    {
        string inputPath = Path.Combine(_workDir, "job-input.cbz");
        string outputFolder = _workDir;
        var context = new PageUpscaleSpoolContext(
            "chapter-77",
            "source-fp",
            DestinationIdentity: "/final/job.cbz"
        );
        var engine = Substitute.For<IOnnxUpscaleEngine>();
        engine
            .UpscaleCbzWithMetadataAsync(
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<int>(),
                Arg.Any<CompressionFormat>(),
                Arg.Any<int?>(),
                Arg.Any<IProgress<UpscaleProgress>?>(),
                Arg.Any<PageUpscaleSpoolContext?>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(
                Task.FromResult<IReadOnlyList<PageUpscaleMetadata>?>([
                    new PageUpscaleMetadata { PageIndex = 0 },
                ])
            );
        var client = new MangaJaNaiWorkerClient(
            engine,
            Substitute.For<IOnnxSessionFactory>(),
            NullLogger<MangaJaNaiWorkerClient>.Instance
        );
        var request = new UpscaleJobRequest
        {
            Id = "job-1",
            InputPath = inputPath,
            OutputFolder = outputFolder,
            Format = CompressionFormat.Webp,
            Scale = ScaleFactor.TwoX,
            Quality = 80,
            SpoolContext = context,
        };

        UpscaleJobResult result = await client.RunJobAsync(
            request,
            null,
            TestContext.Current.CancellationToken,
            null
        );

        await engine
            .Received(1)
            .UpscaleCbzWithMetadataAsync(
                inputPath,
                Arg.Any<string>(),
                (int)ScaleFactor.TwoX,
                CompressionFormat.Webp,
                80,
                Arg.Any<IProgress<UpscaleProgress>?>(),
                context,
                Arg.Any<CancellationToken>()
            );

        // The metadata the engine reported rides out on the job result, not on the single
        // whole-archive file entry.
        Assert.NotNull(result.Pages);
        Assert.Single(result.Pages!);
        Assert.Equal(0, result.Pages![0].PageIndex);
        Assert.Null(result.Files[0].Metadata);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task UpscaleCbzAsync_Default_DeletesPublishedAttemptDirectoryImmediately()
    {
        string source = CreateImageCbz("inline-delete.cbz", ("1.png", 20, 30));
        string finalTarget = Path.Combine(_workDir, "inline-delete-final.cbz");
        string output = Path.Combine(_workDir, "inline-delete-out.cbz");
        PageUpscaleSpoolContext context = CreateContext(
            "chapter-inline-delete",
            source,
            finalTarget
        );

        UpscalerConfig config = CreateConfig();
        var (engine, _) = CreateEngine(config);
        engine.RetainTerminalAttemptsForTests = false;

        await engine.UpscaleCbzAsync(
            source,
            output,
            2,
            CompressionFormat.Webp,
            80,
            null,
            context,
            TestContext.Current.CancellationToken
        );

        Assert.True(File.Exists(output));
        string taskDir = Path.Combine(_spoolDir, "k-chapter-inline-delete");
        Assert.True(
            !Directory.Exists(taskDir) || Directory.GetDirectories(taskDir, "attempt-*").Length == 0
        );
    }

    private UpscalerConfig CreateConfig(string? maxSpoolBytesPerTask = null) =>
        new()
        {
            ModelsDirectory = _modelsDir,
            SpoolDirectory = _spoolDir,
            UseCPU = true,
            MemoryBudgetBytes = "4GiB",
            MaxSpoolBytesPerTask = maxSpoolBytesPerTask,
            ImageFormatConversionRules = [],
            EnableSmartDownscale = false,
        };

    private (TestEngine Engine, PageSpoolStore Store) CreateEngine(
        UpscalerConfig config,
        Func<int, Exception?>? tilerFault = null,
        Action<int>? onTilerCall = null
    )
    {
        IOptions<UpscalerConfig> options = Options.Create(config);
        var factory = new OnnxSessionFactory(options, NullLogger<OnnxSessionFactory>.Instance);
        _sessionFactories.Add(factory);
        var store = new PageSpoolStore(options, NullLogger<PageSpoolStore>.Instance);
        var engine = new TestEngine(factory, options, store, NullLogger<OnnxUpscaleEngine>.Instance)
        {
            TilerFault = tilerFault,
            OnTilerCall = onTilerCall,
            RetainTerminalAttemptsForTests = true,
        };
        return (engine, store);
    }

    private PageUpscaleSpoolContext CreateContext(
        string taskKey,
        string sourcePath,
        string destinationIdentity
    ) =>
        new(
            taskKey,
            Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(sourcePath))),
            destinationIdentity,
            PipelineFingerprint: null,
            SourcePath: sourcePath
        );

    private static string ReadState(string attemptDir) =>
        File.ReadAllText(Path.Combine(attemptDir, "STATE")).Trim();

    private static PageSpoolManifest ReadManifest(string attemptDir) =>
        JsonSerializer.Deserialize<PageSpoolManifest>(
            File.ReadAllText(Path.Combine(attemptDir, "manifest.json"))
        )!;

    private string CreateImageCbz(
        string fileName,
        params (string EntryName, int Width, int Height)[] pages
    ) => CreateImageCbzWithExtras(fileName, pages);

    private string CreateImageCbzWithExtras(
        string fileName,
        (string EntryName, int Width, int Height)[] pages,
        params (string Name, string Content)[] extraText
    )
    {
        string path = Path.Combine(_workDir, fileName);
        using ZipArchive archive = ZipFile.Open(path, ZipArchiveMode.Create);
        foreach ((string entryName, int width, int height) in pages)
        {
            using Image noise = Image
                .Gaussnoise(width, height, mean: 128, sigma: 40)
                .Cast(Enums.BandFormat.Uchar);
            using Image rgb = noise.Bandjoin(noise).Bandjoin(noise);
            byte[] bytes = rgb.WriteToBuffer($".{Path.GetExtension(entryName).TrimStart('.')}");
            ZipArchiveEntry entry = archive.CreateEntry(entryName, CompressionLevel.Optimal);
            using Stream stream = entry.Open();
            stream.Write(bytes);
        }

        foreach ((string name, string content) in extraText)
        {
            ZipArchiveEntry entry = archive.CreateEntry(name, CompressionLevel.Optimal);
            using Stream stream = entry.Open();
            using var writer = new StreamWriter(stream, Encoding.UTF8);
            writer.Write(content);
        }

        return path;
    }

    private static (int Width, int Height) ReadEntrySize(ZipArchiveEntry entry)
    {
        using Stream stream = entry.Open();
        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);
        using Image image = Image.NewFromBuffer(buffer.ToArray());
        return (image.Width, image.Height);
    }

    /// <summary>
    /// A CBZ of solid-colour pages. The noise helper above builds its three bands from copies of
    /// one plane (R=G=B), which the detector correctly calls grayscale; a chapter whose routing
    /// decision the test asserts must therefore be encoded with genuinely colour pages.
    /// </summary>
    private string CreateColourImageCbz(
        string fileName,
        params (string EntryName, int Width, int Height)[] pages
    )
    {
        string path = Path.Combine(_workDir, fileName);
        using ZipArchive archive = ZipFile.Open(path, ZipArchiveMode.Create);
        foreach ((string entryName, int width, int height) in pages)
        {
            byte[] rgb = new byte[width * height * 3];
            for (int i = 0; i < rgb.Length; i += 3)
            {
                rgb[i] = 200;
                rgb[i + 1] = 100;
                rgb[i + 2] = 100;
            }

            using Image image = Image.NewFromMemory(
                rgb,
                width,
                height,
                3,
                NetVips.Enums.BandFormat.Uchar
            );
            byte[] bytes = image.WriteToBuffer(".png");
            ZipArchiveEntry entry = archive.CreateEntry(entryName, CompressionLevel.Optimal);
            using Stream stream = entry.Open();
            stream.Write(bytes);
        }

        return path;
    }

    private sealed class FakePreprocessedInput(string inputPath) : IPreprocessedInput
    {
        public string InputPath { get; } = inputPath;

        public void Dispose() { }
    }

    private sealed class InlineProgress<T>(Action<T> handler) : IProgress<T>
    {
        public void Report(T value) => handler(value);
    }

    /// <summary>
    /// Engine with device seams pinned and the tiler call replaced by deterministic output bytes so
    /// the test can count page inferences and inject deterministic faults/cancellation at exact
    /// page boundaries.
    /// </summary>
    private sealed class TestEngine(
        IOnnxSessionFactory sessionFactory,
        IOptions<UpscalerConfig> config,
        PageSpoolStore pageSpoolStore,
        ILogger<OnnxUpscaleEngine> logger
    )
        : OnnxUpscaleEngine(
            sessionFactory,
            config,
            Substitute.For<IDeviceMemoryCalibrator>(),
            logger,
            pageSpoolStore
        )
    {
        private int _tilerCalls;

        public int TilerCalls => Volatile.Read(ref _tilerCalls);

        public Func<int, Exception?>? TilerFault { get; init; }

        public Action<int>? OnTilerCall { get; init; }

        protected internal override long ReadAutoVramBudget(int deviceId, long ownSessionBytes) =>
            4L * 1024 * 1024 * 1024;

        protected internal override long? ReadProcessMemoryBytes(int deviceId) => null;

        protected internal override (long VramUsed, long GttUsed) ReadDeviceMemoryUsage(
            int deviceId
        ) => (0, 0);

        protected internal override byte[] UpscaleViaTiler(
            byte[] rgbBytes,
            int width,
            int height,
            int scale,
            InferenceSession session,
            OnnxTiler.TileSplit split,
            CancellationToken cancellationToken
        )
        {
            cancellationToken.ThrowIfCancellationRequested();
            int call = Interlocked.Increment(ref _tilerCalls);
            OnTilerCall?.Invoke(call);
            cancellationToken.ThrowIfCancellationRequested();
            Exception? fault = TilerFault?.Invoke(call);
            if (fault is not null)
            {
                throw fault;
            }

            int outWidth = checked(width * scale);
            int outHeight = checked(height * scale);
            byte[] output = new byte[checked(outWidth * outHeight * 3)];
            byte fill = (byte)(40 + (call * 53 % 180));
            for (int i = 0; i < output.Length; i++)
            {
                output[i] = (byte)((fill + (i % 23)) % 256);
            }

            return output;
        }
    }
}
