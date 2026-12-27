using MangaIngestWithUpscaling.Shared.Data.LibraryManagement;
using MangaIngestWithUpscaling.Shared.Services.ImageProcessing;
using MangaIngestWithUpscaling.Shared.Services.Inference;
using MangaIngestWithUpscaling.Shared.Services.Upscaling;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Xunit;

namespace MangaIngestWithUpscaling.Shared.Tests.Services.Upscaling;

/// <summary>
/// The streamed-chapter page pipeline's handling of engine exceptions that are not the page's
/// fault: these must leave the client unconverted, because converting them into a per-page error
/// escalates as a permanent chapter failure that drops the spool of already-upscaled pages — the
/// exact outcome <c>RemoteTaskProcessor.ClassifyStreamingFailure</c>'s Transient branch exists to
/// prevent.
/// </summary>
public class MangaJaNaiWorkerClientTests
{
    public static TheoryData<Func<Exception>, Type> RecoverableEngineFailures =>
        new()
        {
            // The engine's own comment for the all-NaN case relies on the transient classification
            // holding here ("a driver reset can produce it"), which it did not until the exception
            // was let out of the per-page catch.
            { () => new NonFiniteModelOutputException(), typeof(NonFiniteModelOutputException) },
            // A session/eviction race racing the page: the same class on the shutdown side.
            { () => new ObjectDisposedException("session"), typeof(ObjectDisposedException) },
        };

    [Theory]
    [Trait("Category", "Unit")]
    [MemberData(nameof(RecoverableEngineFailures))]
    public async Task RunChapterAsync_RecoversableEngineFailure_PropagatesInsteadOfFailingThePage(
        Func<Exception> failure,
        Type expectedType
    )
    {
        // The engine throws these for a mis-executing provider or a shutdown race, both of which
        // a freshly built session or a restart can change. Recorded as a per-page error they
        // ended the chapter permanently and dropped the already-upscaled pages' spool; left
        // unconverted they reach the worker's streaming classifier, which requeues the task with
        // the spool intact (bounded by the soft-failure cap).
        var engine = Substitute.For<IOnnxUpscaleEngine>();
        engine
            .UpscaleFileStagedWithMetadataAsync(
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<int>(),
                Arg.Any<CompressionFormat>(),
                Arg.Any<int?>(),
                Arg.Any<CancellationToken>(),
                Arg.Any<double?>(),
                Arg.Any<PreprocessedPageMetadata?>()
            )
            .Returns(_ => Task.FromException<StagedUpscaleResult>(failure()));

        var client = new MangaJaNaiWorkerClient(
            engine,
            Substitute.For<IOnnxSessionFactory>(),
            NullLogger<MangaJaNaiWorkerClient>.Instance
        );

        string outputDir = Directory.CreateTempSubdirectory("worker_client").FullName;
        try
        {
            var request = new ChapterJobRequest
            {
                Id = "job",
                OutputFolder = outputDir,
                Format = CompressionFormat.Webp,
                Scale = ScaleFactor.TwoX,
                TotalPages = 1,
            };

            var reported = new List<UpscaleJobFile>();

            Exception thrown = await Assert.ThrowsAnyAsync<Exception>(() =>
                client.RunChapterAsync(
                    request,
                    OnePage(),
                    progress: null,
                    onPageDone: reported.Add,
                    cancellationToken: CancellationToken.None,
                    timeout: null
                )
            );
            Assert.IsType(expectedType, thrown);

            // No per-page error was recorded: the exception left the pipeline as itself, which
            // is what the classifier needs to see.
            Assert.Empty(reported);
        }
        finally
        {
            Directory.Delete(outputDir, true);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task RunChapterAsync_AggregateWithAPermanentFirstAndIoSecond_PropagatesAsInfrastructure()
    {
        // The classifier's own doc names "an IOException inside an AggregateException" as the
        // retryable case it must see. When the walk followed only InnerException, the first sibling
        // (the permanent one) hid the IO failure, so the page was recorded as a per-page error instead
        // of the task being requeued with its spool.
        var engine = Substitute.For<IOnnxUpscaleEngine>();
        engine
            .UpscaleFileStagedWithMetadataAsync(
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<int>(),
                Arg.Any<CompressionFormat>(),
                Arg.Any<int?>(),
                Arg.Any<CancellationToken>(),
                Arg.Any<double?>(),
                Arg.Any<PreprocessedPageMetadata?>()
            )
            .Returns(_ =>
                Task.FromException<StagedUpscaleResult>(
                    new AggregateException(
                        new InvalidOperationException("permanent"),
                        new IOException("disk gone")
                    )
                )
            );

        var client = new MangaJaNaiWorkerClient(
            engine,
            Substitute.For<IOnnxSessionFactory>(),
            NullLogger<MangaJaNaiWorkerClient>.Instance
        );

        string outputDir = Directory.CreateTempSubdirectory("worker_client_aggregate").FullName;
        try
        {
            var request = new ChapterJobRequest
            {
                Id = "job",
                OutputFolder = outputDir,
                Format = CompressionFormat.Webp,
                Scale = ScaleFactor.TwoX,
                TotalPages = 1,
            };

            var reported = new List<UpscaleJobFile>();

            await Assert.ThrowsAsync<AggregateException>(() =>
                client.RunChapterAsync(
                    request,
                    OnePage(),
                    progress: null,
                    onPageDone: reported.Add,
                    cancellationToken: CancellationToken.None,
                    timeout: null
                )
            );

            Assert.Empty(reported);
        }
        finally
        {
            Directory.Delete(outputDir, true);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task RunChapterAsync_WhenTheEngineStalls_SurfacesTheInactivityTimeout()
    {
        // The engine's staged write task never completes on its own but observes the linked
        // cancellation token, the way the real engine's encoder does. The client's inactivity clock
        // (timeoutCts.CancelAfter) must fire and its OperationCanceledException catch must turn the
        // cancellation into a TimeoutException — the transient signal the streaming classifier
        // requeues. Without either the chapter would hang (the WaitAsync bound catches that) or the
        // raw OCE would escape as a permanent failure.
        var engine = Substitute.For<IOnnxUpscaleEngine>();
        engine
            .UpscaleFileStagedWithMetadataAsync(
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<int>(),
                Arg.Any<CompressionFormat>(),
                Arg.Any<int?>(),
                Arg.Any<CancellationToken>(),
                Arg.Any<double?>(),
                Arg.Any<PreprocessedPageMetadata?>()
            )
            .Returns(ci =>
                Task.FromResult(
                    new StagedUpscaleResult(NeverCompletingWrite(ci.Arg<CancellationToken>()), null)
                )
            );

        var client = new MangaJaNaiWorkerClient(
            engine,
            Substitute.For<IOnnxSessionFactory>(),
            NullLogger<MangaJaNaiWorkerClient>.Instance
        );

        string outputDir = Directory.CreateTempSubdirectory("worker_client_timeout").FullName;
        try
        {
            var request = new ChapterJobRequest
            {
                Id = "stalled",
                OutputFolder = outputDir,
                Format = CompressionFormat.Webp,
                Scale = ScaleFactor.TwoX,
                TotalPages = 1,
            };

            var reported = new List<UpscaleJobFile>();

            TimeoutException error = await Assert
                .ThrowsAsync<TimeoutException>(() =>
                    client.RunChapterAsync(
                        request,
                        OnePage(),
                        progress: null,
                        onPageDone: reported.Add,
                        cancellationToken: CancellationToken.None,
                        timeout: TimeSpan.FromMilliseconds(200)
                    )
                )
                .WaitAsync(TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken);

            Assert.Contains("inactivity", error.Message, StringComparison.Ordinal);
            Assert.Empty(reported);
        }
        finally
        {
            Directory.Delete(outputDir, true);
        }
    }

    [Theory]
    [InlineData(7.5)]
    [InlineData(null)]
    [Trait("Category", "Unit")]
    public async Task RunChapterAsync_ForwardsTheChapterThresholdToTheEngine(double? threshold)
    {
        // The streamed chapter carries the threshold the server resolved for it; the engine call
        // must receive it verbatim. A client that dropped it or coerced it into its own default
        // would route the pages under a setting the server never described. A null chapter (an
        // older server that sends no preprocessing options) must forward null, leaving the engine
        // to fall back to the worker's own configuration.
        double? forwarded = null;
        var engine = Substitute.For<IOnnxUpscaleEngine>();
        engine
            .UpscaleFileStagedWithMetadataAsync(
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<int>(),
                Arg.Any<CompressionFormat>(),
                Arg.Any<int?>(),
                Arg.Any<CancellationToken>(),
                Arg.Any<double?>(),
                Arg.Any<PreprocessedPageMetadata?>()
            )
            .Returns(ci =>
            {
                forwarded = ci.ArgAt<double?>(6);
                return Task.FromResult(new StagedUpscaleResult(Task.CompletedTask, null));
            });

        var client = new MangaJaNaiWorkerClient(
            engine,
            Substitute.For<IOnnxSessionFactory>(),
            NullLogger<MangaJaNaiWorkerClient>.Instance
        );

        string outputDir = Directory.CreateTempSubdirectory("worker_client_threshold").FullName;
        try
        {
            var request = new ChapterJobRequest
            {
                Id = "job",
                OutputFolder = outputDir,
                Format = CompressionFormat.Webp,
                Scale = ScaleFactor.TwoX,
                TotalPages = 1,
                GrayscaleDetectionThreshold = threshold,
            };

            await client.RunChapterAsync(
                request,
                OnePage(),
                progress: null,
                onPageDone: _ => { },
                cancellationToken: CancellationToken.None,
                timeout: null
            );

            Assert.Equal(threshold, forwarded);
            await engine
                .Received(1)
                .UpscaleFileStagedWithMetadataAsync(
                    Arg.Any<string>(),
                    Arg.Any<string>(),
                    Arg.Any<int>(),
                    Arg.Any<CompressionFormat>(),
                    Arg.Any<int?>(),
                    Arg.Any<CancellationToken>(),
                    Arg.Any<double?>(),
                    Arg.Any<PreprocessedPageMetadata?>()
                );
        }
        finally
        {
            Directory.Delete(outputDir, true);
        }
    }

    [Theory]
    [InlineData(7.5)]
    [InlineData(null)]
    [Trait("Category", "Unit")]
    public async Task RunJobAsync_CbzBranch_ForwardsTheJobThresholdToTheEngine(double? threshold)
    {
        // The whole-CBZ branch carries the job's threshold to the engine verbatim: the forced
        // legacy colour-route repair runs through this branch with the threshold its analysis
        // persisted, and a client that dropped it would route the pages under the worker's own
        // configuration instead of the snapshot the repair carries. A job without an override
        // (null) must forward null, leaving the engine to fall back to the worker's own
        // configuration.
        double? forwarded = null;
        var engine = Substitute.For<IOnnxUpscaleEngine>();
        engine
            .UpscaleCbzWithMetadataAsync(
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<int>(),
                Arg.Any<CompressionFormat>(),
                Arg.Any<int?>(),
                Arg.Any<IProgress<UpscaleProgress>?>(),
                Arg.Any<CancellationToken>(),
                Arg.Any<double?>()
            )
            .Returns(ci =>
            {
                forwarded = ci.ArgAt<double?>(7);
                return Task.FromResult<IReadOnlyList<PageUpscaleMetadata>?>(null);
            });

        var client = new MangaJaNaiWorkerClient(
            engine,
            Substitute.For<IOnnxSessionFactory>(),
            NullLogger<MangaJaNaiWorkerClient>.Instance
        );

        string outputDir = Directory.CreateTempSubdirectory("worker_client_cbz_threshold").FullName;
        try
        {
            var request = new UpscaleJobRequest
            {
                Id = "job",
                // The CBZ branch keys off the extension alone; the engine is substituted, so no
                // archive is ever read or written.
                InputPath = Path.Combine(outputDir, "chapter.cbz"),
                OutputFolder = outputDir,
                Format = CompressionFormat.Webp,
                Scale = ScaleFactor.TwoX,
                GrayscaleDetectionThreshold = threshold,
            };

            await client.RunJobAsync(
                request,
                progress: null,
                cancellationToken: CancellationToken.None,
                timeout: null
            );

            Assert.Equal(threshold, forwarded);
        }
        finally
        {
            Directory.Delete(outputDir, true);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task RunJobAsync_CbzSpoolBranch_ForwardsTheJobThresholdAndSpoolContextToTheEngine()
    {
        // The spool-aware whole-CBZ branch carries the job's threshold and the spool identity to
        // the engine verbatim: the forced legacy colour-route repair runs through this branch
        // with the threshold its analysis persisted and the spool context of its run. A client
        // that dropped either would route the pages under the worker's own configuration, or
        // break the spool's resume identity across retries.
        double? forwarded = null;
        PageUpscaleSpoolContext? forwardedSpoolContext = null;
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
                Arg.Any<CancellationToken>(),
                Arg.Any<double?>()
            )
            .Returns(ci =>
            {
                forwarded = ci.ArgAt<double?>(8);
                forwardedSpoolContext = ci.ArgAt<PageUpscaleSpoolContext?>(6);
                return Task.FromResult<IReadOnlyList<PageUpscaleMetadata>?>(null);
            });

        var client = new MangaJaNaiWorkerClient(
            engine,
            Substitute.For<IOnnxSessionFactory>(),
            NullLogger<MangaJaNaiWorkerClient>.Instance
        );

        string outputDir = Directory
            .CreateTempSubdirectory("worker_client_cbz_spool_threshold")
            .FullName;
        try
        {
            PageUpscaleSpoolContext spoolContext = new("repair-job", "source-fingerprint");
            var request = new UpscaleJobRequest
            {
                Id = "job",
                // The CBZ branch keys off the extension alone; the engine is substituted, so no
                // archive is ever read or written.
                InputPath = Path.Combine(outputDir, "chapter.cbz"),
                OutputFolder = outputDir,
                Format = CompressionFormat.Webp,
                Scale = ScaleFactor.TwoX,
                GrayscaleDetectionThreshold = 7.5,
                SpoolContext = spoolContext,
            };

            await client.RunJobAsync(
                request,
                progress: null,
                cancellationToken: CancellationToken.None,
                timeout: null
            );

            Assert.Equal(7.5, forwarded);
            Assert.Equal(spoolContext, forwardedSpoolContext);
        }
        finally
        {
            Directory.Delete(outputDir, true);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task RunChapterAsync_CarriesPerPageMetadataAndStampsTheManifestIndex()
    {
        // The engine captured each page's metadata with page index 0 (it does not know the
        // manifest position) and no execution side; the client must stamp the manifest index onto
        // the file that reports the page. Two pages with different preprocessing also prove the
        // metadata travels with its own page: a finalize step that read shared state instead of
        // the pending tuple would describe both pages with the first page's model.
        var engine = Substitute.For<IOnnxUpscaleEngine>();
        List<PreprocessedPageMetadata?> forwardedPreprocessing = [];
        int call = 0;
        engine
            .UpscaleFileStagedWithMetadataAsync(
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<int>(),
                Arg.Any<CompressionFormat>(),
                Arg.Any<int?>(),
                Arg.Any<CancellationToken>(),
                Arg.Any<double?>(),
                Arg.Any<PreprocessedPageMetadata?>()
            )
            .Returns(ci =>
            {
                forwardedPreprocessing.Add(ci.ArgAt<PreprocessedPageMetadata?>(7));
                return Task.FromResult(
                    new StagedUpscaleResult(
                        Task.CompletedTask,
                        new PageUpscaleMetadata
                        {
                            // The engine's placeholder: the client replaces it with the manifest
                            // position of the page being reported.
                            PageIndex = 99,
                            ModelFileName = call++ == 0 ? "model-a.onnx" : "model-b.onnx",
                            ExecutionSide = UpscaleExecutionSide.Unknown,
                        }
                    )
                );
            });

        var client = new MangaJaNaiWorkerClient(
            engine,
            Substitute.For<IOnnxSessionFactory>(),
            NullLogger<MangaJaNaiWorkerClient>.Instance
        );

        string outputDir = Directory.CreateTempSubdirectory("worker_client_metadata").FullName;
        try
        {
            PreprocessedPageMetadata firstPreprocessing = new(
                EntryName: "page0.png",
                Width: 100,
                Height: 150,
                IsGrayscale: null,
                MaxDimension: 1000,
                MaxDimensionSelected: true,
                MaxDimensionApplied: false,
                SmartDownscaleFactor: 0.5
            );
            PreprocessedPageMetadata secondPreprocessing = new(
                EntryName: "page1.png",
                Width: 80,
                Height: 120,
                IsGrayscale: null,
                MaxDimension: 2000,
                MaxDimensionSelected: true,
                MaxDimensionApplied: true,
                SmartDownscaleFactor: null
            );

            var request = new ChapterJobRequest
            {
                Id = "job",
                OutputFolder = outputDir,
                Format = CompressionFormat.Webp,
                Scale = ScaleFactor.TwoX,
                TotalPages = 2,
            };

            UpscaleJobResult result = await client.RunChapterAsync(
                request,
                TwoPages(
                    new ChapterPage(0, "page0.png", "page0.png", firstPreprocessing),
                    new ChapterPage(1, "page1.png", "page1.png", secondPreprocessing)
                ),
                progress: null,
                onPageDone: _ => { },
                cancellationToken: CancellationToken.None,
                timeout: null
            );

            Assert.Equal(2, result.Files.Count);
            Assert.All(result.Files, file => Assert.Equal(UpscaleJobStatus.Success, file.Status));
            Assert.NotNull(result.Files[0].Metadata);
            Assert.Equal(0, result.Files[0].Metadata!.PageIndex);
            Assert.Equal("model-a.onnx", result.Files[0].Metadata!.ModelFileName);
            Assert.NotNull(result.Files[1].Metadata);
            Assert.Equal(1, result.Files[1].Metadata!.PageIndex);
            Assert.Equal("model-b.onnx", result.Files[1].Metadata!.ModelFileName);
            // The streamed path reports metadata per file, not as a whole-chapter list.
            Assert.Null(result.Pages);

            // Each engine call received its own page's preprocessing metadata.
            Assert.Same(firstPreprocessing, forwardedPreprocessing[0]);
            Assert.Same(secondPreprocessing, forwardedPreprocessing[1]);
        }
        finally
        {
            Directory.Delete(outputDir, true);
        }
    }

    private static async Task NeverCompletingWrite(CancellationToken cancellationToken)
    {
        await Task.Delay(Timeout.Infinite, cancellationToken);
    }

    private static async IAsyncEnumerable<ChapterPage> OnePage()
    {
        yield return new ChapterPage(0, "page0.png", "page0.png");
    }

    private static async IAsyncEnumerable<ChapterPage> TwoPages(params ChapterPage[] pages)
    {
        foreach (ChapterPage page in pages)
        {
            yield return page;
        }
    }
}
