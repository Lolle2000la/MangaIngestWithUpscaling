using System.IO.Compression;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Google.Protobuf;
using Grpc.Core;
using MangaIngestWithUpscaling.Api.Upscaling;
using MangaIngestWithUpscaling.RemoteWorker.Background;
using MangaIngestWithUpscaling.Shared.Configuration;
using MangaIngestWithUpscaling.Shared.Constants;
using MangaIngestWithUpscaling.Shared.Data.Analysis;
using MangaIngestWithUpscaling.Shared.Services.Analysis;
using MangaIngestWithUpscaling.Shared.Services.ImageProcessing;
using MangaIngestWithUpscaling.Shared.Services.Inference;
using MangaIngestWithUpscaling.Shared.Services.Upscaling;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Xunit;
// Both the generated proto types and the shared DTOs are imported above; the proto
// PageUpscaleMetadata and the shared record share a name, so the wire side is qualified.
using ProtoPageUpscaleMetadata = MangaIngestWithUpscaling.Api.Upscaling.PageUpscaleMetadata;
using SharedCompressionFormat = MangaIngestWithUpscaling.Shared.Data.LibraryManagement.CompressionFormat;
using SharedPageUpscaleMetadata = MangaIngestWithUpscaling.Shared.Services.Upscaling.PageUpscaleMetadata;
using SharedScaleFactor = MangaIngestWithUpscaling.Shared.Data.LibraryManagement.ScaleFactor;
using UpscalerProfile = MangaIngestWithUpscaling.Shared.Data.LibraryManagement.UpscalerProfile;

namespace MangaIngestWithUpscaling.RemoteWorker.Tests.Background;

/// <summary>
/// Drives the real <see cref="PageStreamClient"/> against a stubbed gRPC server (a substituted
/// generated client) and a fake local worker, so the fetch/upload/resume wiring is exercised
/// without a real server, database or upscaler.
/// </summary>
[Collection("ServerCapabilitiesState")]
public class PageStreamClientTests
{
    private static readonly UpscalerProfile Profile = new()
    {
        Name = "test",
        CompressionFormat = SharedCompressionFormat.Webp,
        ScalingFactor = SharedScaleFactor.TwoX,
        Quality = 80,
    };

    [Fact]
    [Trait("Category", "Unit")]
    public async Task RunAsync_StreamsAndAssemblesTheChapter()
    {
        string directory = Directory.CreateTempSubdirectory("page_stream").FullName;
        try
        {
            string source = CreateSourceCbz(directory);
            string destination = Path.Combine(directory, "out.cbz");
            var server = new FakePageServer(source, destination);
            var client = server.CreateClient();
            var sut = CreateClient(new FakeWorkerClient());

            await sut.RunAsync(client, 1, Profile, CancellationToken.None);

            Assert.Equal(new[] { 0, 1 }, server.RequestedPages);
            Assert.True(File.Exists(destination));

            using ZipArchive zip = ZipFile.OpenRead(destination);
            Assert.Equal(
                new[] { "001.webp", "002.webp", "ComicInfo.xml" },
                zip.Entries.Select(e => e.FullName)
            );
            Assert.Equal(new byte[] { 3, 2, 1 }, ReadEntry(zip, "001.webp"));
            Assert.Equal(new byte[] { 6, 5, 4 }, ReadEntry(zip, "002.webp"));
            Assert.Equal("<ComicInfo/>"u8.ToArray(), ReadEntry(zip, "ComicInfo.xml"));
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task RunAsync_OmitsUnknownProgressFieldsFromKeepAlives()
    {
        // A keep-alive must only carry the optional progress fields the engine actually reported.
        // Sending an unset total/current/phase as an explicit 0/"" would make the server regress the
        // UI to 0/total (proto3 optional presence is what the server keys on).
        string directory = Directory.CreateTempSubdirectory("page_stream_progress").FullName;
        try
        {
            string source = CreateSourceCbz(directory);
            string destination = Path.Combine(directory, "out.cbz");
            var server = new FakePageServer(source, destination);
            var client = server.CreateClient();

            var worker = Substitute.For<IMangaJaNaiWorkerClient>();
            worker
                .RunChapterAsync(
                    Arg.Any<ChapterJobRequest>(),
                    Arg.Any<IAsyncEnumerable<ChapterPage>>(),
                    Arg.Any<IProgress<UpscaleProgress>?>(),
                    Arg.Any<Action<UpscaleJobFile>>(),
                    Arg.Any<CancellationToken>(),
                    Arg.Any<TimeSpan?>()
                )
                .Returns(async ci =>
                {
                    ci.ArgAt<IProgress<UpscaleProgress>?>(2)
                        ?.Report(new UpscaleProgress(null, null, null, null));
                    // Wait for the reporter to flush a keep-alive before ending the chapter, so the
                    // assertion below cannot race the 500 ms debounce.
                    await server.FirstKeepAlive.Task.WaitAsync(
                        TimeSpan.FromSeconds(30),
                        ci.ArgAt<CancellationToken>(4)
                    );
                    return new UpscaleJobResult("chapter", "ok", new List<UpscaleJobFile>(), 0);
                });

            await CreateClient(worker)
                .RunAsync(client, 1, Profile, TestContext.Current.CancellationToken);

            KeepAliveRequest keepAlive = await server.FirstKeepAlive.Task;
            Assert.Equal(1, keepAlive.TaskId);
            Assert.False(keepAlive.HasTotal);
            Assert.False(keepAlive.HasCurrent);
            Assert.False(keepAlive.HasPhase);
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task RunAsync_UsesTheServersPreprocessingOptions()
    {
        // The server owns the preprocessing settings, so the worker must apply the options the
        // manifest carries, not its own (here: disabled) configuration.
        string directory = Directory.CreateTempSubdirectory("page_stream_preprocess").FullName;
        try
        {
            string source = CreateSourceCbz(directory);
            string destination = Path.Combine(directory, "out.cbz");
            var server = new FakePageServer(source, destination)
            {
                PreprocessingJson = JsonSerializer.Serialize(
                    new ImagePreprocessingOptions { MaxDimension = 1234 },
                    SharedJsonContext.Default.ImagePreprocessingOptions
                ),
            };
            var client = server.CreateClient();
            var resize = Substitute.For<IImageResizeService>();
            var sut = CreateClient(
                new FakeWorkerClient(),
                CreateScopeFactory(resize),
                new UpscalerConfig { ImageFormatConversionRules = [] }
            );

            await sut.RunAsync(client, 1, Profile, TestContext.Current.CancellationToken);

            await resize
                .Received(server.Pages.Count)
                .PreprocessImageInPlaceWithMetadataAsync(
                    Arg.Any<string>(),
                    Arg.Is<ImagePreprocessingOptions>(o => o.MaxDimension == 1234),
                    Arg.Any<CancellationToken>()
                );
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task RunAsync_RoundTripsFullServerPreprocessingOptions()
    {
        // The server serializes through SharedJsonContext and the worker deserializes through the
        // same source-generated contract; conversions and smart downscale must survive intact.
        string directory = Directory.CreateTempSubdirectory("page_stream_preprocess_full").FullName;
        try
        {
            string source = CreateSourceCbz(directory);
            string destination = Path.Combine(directory, "out.cbz");
            var options = new ImagePreprocessingOptions
            {
                MaxDimension = 1234,
                EnableSmartDownscale = true,
                SmartDownscaleThreshold = 22.5,
                SmartDownscaleFactor = 0.5,
                GrayscaleDetectionThreshold = 7.5,
                FormatConversionRules =
                [
                    new ImageFormatConversionRule
                    {
                        FromFormat = ".png",
                        ToFormat = ".webp",
                        Quality = 88,
                    },
                ],
            };
            var server = new FakePageServer(source, destination)
            {
                PreprocessingJson = JsonSerializer.Serialize(
                    options,
                    SharedJsonContext.Default.ImagePreprocessingOptions
                ),
            };
            var client = server.CreateClient();
            var resize = Substitute.For<IImageResizeService>();
            var sut = CreateClient(
                new FakeWorkerClient(),
                CreateScopeFactory(resize),
                new UpscalerConfig { ImageFormatConversionRules = [] }
            );

            await sut.RunAsync(client, 1, Profile, TestContext.Current.CancellationToken);

            await resize
                .Received(server.Pages.Count)
                .PreprocessImageInPlaceWithMetadataAsync(
                    Arg.Any<string>(),
                    Arg.Is<ImagePreprocessingOptions>(o =>
                        o.MaxDimension == 1234
                        && o.EnableSmartDownscale
                        && o.SmartDownscaleThreshold == 22.5
                        && o.SmartDownscaleFactor == 0.5
                        && o.GrayscaleDetectionThreshold == 7.5
                        && o.FormatConversionRules.Count == 1
                        && o.FormatConversionRules[0].FromFormat == ".png"
                        && o.FormatConversionRules[0].ToFormat == ".webp"
                        && o.FormatConversionRules[0].Quality == 88
                    ),
                    Arg.Any<CancellationToken>()
                );
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task RunAsync_PassesTheServersGrayscaleThresholdToTheChapterRequest()
    {
        // The manifest's preprocessing threshold must reach the chapter request the worker drives
        // the engine with: the server hashed its options into the chapter identity, so the pages
        // have to be routed under the server's threshold, not the worker's own (here a
        // distinguishable 20).
        string directory = Directory
            .CreateTempSubdirectory("page_stream_grayscale_threshold")
            .FullName;
        try
        {
            string source = CreateSourceCbz(directory);
            string destination = Path.Combine(directory, "out.cbz");
            var server = new FakePageServer(source, destination)
            {
                PreprocessingJson = JsonSerializer.Serialize(
                    new ImagePreprocessingOptions
                    {
                        MaxDimension = 1234,
                        GrayscaleDetectionThreshold = 7.5,
                    },
                    SharedJsonContext.Default.ImagePreprocessingOptions
                ),
            };
            var client = server.CreateClient();
            var worker = new FakeWorkerClient();
            var sut = CreateClient(
                worker,
                CreateScopeFactory(Substitute.For<IImageResizeService>()),
                new UpscalerConfig
                {
                    ImageFormatConversionRules = [],
                    GrayscaleDetectionThreshold = 20,
                }
            );

            await sut.RunAsync(client, 1, Profile, TestContext.Current.CancellationToken);

            Assert.Equal(7.5, worker.LastRequest?.GrayscaleDetectionThreshold);
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task RunAsync_PreprocessingJsonWithoutTheThresholdField_CarriesTheResolvedDefault()
    {
        // An older server whose PreprocessingJson predates GrayscaleDetectionThreshold: the
        // payload parses, System.Text.Json leaves the property at ImagePreprocessingOptions'
        // default (12.0), and that resolved default — not the worker's own config (here a
        // distinguishable 20) — is what the chapter carries. Null would mean "no payload at
        // all", which is a different case.
        string directory = Directory
            .CreateTempSubdirectory("page_stream_preprocess_old_server")
            .FullName;
        try
        {
            string source = CreateSourceCbz(directory);
            string destination = Path.Combine(directory, "out.cbz");
            var server = new FakePageServer(source, destination)
            {
                PreprocessingJson = """{"MaxDimension":1234}""",
            };
            var client = server.CreateClient();
            var worker = new FakeWorkerClient();
            var sut = CreateClient(
                worker,
                CreateScopeFactory(Substitute.For<IImageResizeService>()),
                new UpscalerConfig
                {
                    ImageFormatConversionRules = [],
                    GrayscaleDetectionThreshold = 20,
                }
            );

            await sut.RunAsync(client, 1, Profile, TestContext.Current.CancellationToken);

            Assert.Equal(12.0, worker.LastRequest?.GrayscaleDetectionThreshold);
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task RunAsync_MalformedPreprocessingJson_FailsInsteadOfUsingWorkerConfig()
    {
        // A non-empty payload that cannot be parsed must not silently fall back to the worker's own
        // preprocessing: the server hashed its options into the chapter identity, so preprocessing
        // under different options would produce pages it did not describe.
        string directory = Directory.CreateTempSubdirectory("page_stream_preprocess_bad").FullName;
        try
        {
            string source = CreateSourceCbz(directory);
            string destination = Path.Combine(directory, "out.cbz");
            var server = new FakePageServer(source, destination)
            {
                PreprocessingJson = "{ not valid json",
            };
            var client = server.CreateClient();
            var resize = Substitute.For<IImageResizeService>();
            var sut = CreateClient(
                new FakeWorkerClient(),
                CreateScopeFactory(resize),
                new UpscalerConfig { ImageFormatConversionRules = [] }
            );

            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                sut.RunAsync(client, 1, Profile, TestContext.Current.CancellationToken)
            );

            Assert.Empty(resize.ReceivedCalls());
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task RunAsync_WithAWindowsIllegalSourceName_StreamsIt()
    {
        // The server preserves legal-on-Linux names like "a:b.jpg"; the worker must not build a path
        // that Windows forbids (the page index alone names the local file).
        string directory = Directory.CreateTempSubdirectory("page_stream_illegal").FullName;
        try
        {
            string source = Path.Combine(directory, "source.cbz");
            using (ZipArchive zip = ZipFile.Open(source, ZipArchiveMode.Create))
            {
                WriteEntry(zip, "a:b.jpg", new byte[] { 1, 2, 3 });
            }

            string destination = Path.Combine(directory, "out.cbz");
            var server = new FakePageServer(source, destination);
            var client = server.CreateClient();
            var sut = CreateClient(new FakeWorkerClient());

            await sut.RunAsync(client, 1, Profile, TestContext.Current.CancellationToken);

            Assert.Equal(new[] { 0 }, server.RequestedPages);
            Assert.True(File.Exists(destination));
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task RunAsync_MultiChunkPage_ReassemblesEveryByte()
    {
        // A page larger than the 1 MiB upload chunk size (and the fetch chunk size) must survive the
        // multi-chunk download and upload without truncation or reordering.
        string directory = Directory.CreateTempSubdirectory("page_stream_multichunk").FullName;
        try
        {
            byte[] payload = new byte[(1024 * 1024) + 4096];
            for (int i = 0; i < payload.Length; i++)
            {
                payload[i] = (byte)(i % 251);
            }

            string source = Path.Combine(directory, "source.cbz");
            using (ZipArchive zip = ZipFile.Open(source, ZipArchiveMode.Create))
            {
                WriteEntry(zip, "001.jpg", payload);
            }

            string destination = Path.Combine(directory, "out.cbz");
            var server = new FakePageServer(source, destination);
            var client = server.CreateClient();
            var sut = CreateClient(new FakeWorkerClient());

            await sut.RunAsync(client, 1, Profile, TestContext.Current.CancellationToken);

            // The fake worker "upscales" by reversing the bytes.
            Assert.Equal(payload.Reverse().ToArray(), server.Uploaded[0]);
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task RunAsync_WithTheRealWorkerClient_UploadsEveryUpscaledPage()
    {
        // Regression: PageStreamClient keys a finished page by the worker page name, so
        // MangaJaNaiWorkerClient must report ChapterPage.Name as UpscaleJobFile.Input. Reporting the
        // local temp path instead left every page unmatched, uploaded nothing, and failed the
        // chapter. This drives the real producer (not FakeWorkerClient) so that contract is pinned.
        string directory = Directory.CreateTempSubdirectory("page_stream_real_worker").FullName;
        try
        {
            string source = CreateSourceCbz(directory);
            string destination = Path.Combine(directory, "out.cbz");
            var server = new FakePageServer(source, destination);
            var client = server.CreateClient();

            // No GPU/model needed: "upscale" by reversing the fetched source bytes into the staged
            // output path, exactly as FakeWorkerClient does, so the upload carries upscaled bytes.
            var engine = Substitute.For<IOnnxUpscaleEngine>();
            engine
                .UpscaleFileStagedWithMetadataAsync(
                    Arg.Any<string>(),
                    Arg.Any<string>(),
                    Arg.Any<int>(),
                    Arg.Any<SharedCompressionFormat>(),
                    Arg.Any<int?>(),
                    Arg.Any<CancellationToken>(),
                    Arg.Any<double?>(),
                    Arg.Any<PreprocessedPageMetadata?>()
                )
                .Returns(ci =>
                    Task.FromResult(
                        new StagedUpscaleResult(
                            ReverseIntoAsync(ci.ArgAt<string>(0), ci.ArgAt<string>(1)),
                            null
                        )
                    )
                );

            var worker = new MangaJaNaiWorkerClient(
                engine,
                Substitute.For<IOnnxSessionFactory>(),
                NullLogger<MangaJaNaiWorkerClient>.Instance
            );
            var sut = CreateClient(worker);

            // A name/path mismatch makes this throw InvalidOperationException("Page upscaling failed").
            await sut.RunAsync(client, 1, Profile, TestContext.Current.CancellationToken);

            Assert.Equal(new[] { 0, 1 }, server.RequestedPages);
            Assert.True(File.Exists(destination));

            using ZipArchive zip = ZipFile.OpenRead(destination);
            // The assembled chapter must hold the upscaled pixels, not the fetched source (1,2,3 /
            // 4,5,6), and each page must map back to its own index.
            Assert.Equal(new byte[] { 3, 2, 1 }, ReadEntry(zip, "001.webp"));
            Assert.Equal(new byte[] { 6, 5, 4 }, ReadEntry(zip, "002.webp"));
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    private static async Task ReverseIntoAsync(string inputPath, string outputPath)
    {
        byte[] source = await File.ReadAllBytesAsync(inputPath);
        await File.WriteAllBytesAsync(outputPath, source.Reverse().ToArray());
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task RunAsync_ResumesAtTheFirstMissingPageAfterADrop()
    {
        string directory = Directory.CreateTempSubdirectory("page_stream_resume").FullName;
        try
        {
            string source = CreateSourceCbz(directory);
            string destination = Path.Combine(directory, "out.cbz");
            var server = new FakePageServer(source, destination);
            var client = server.CreateClient();

            // First run: the worker drops after the first page, which has already been uploaded.
            var droppingWorker = new FakeWorkerClient { DropAfterPages = 1 };
            var sut = CreateClient(droppingWorker);
            await Assert.ThrowsAnyAsync<Exception>(() =>
                sut.RunAsync(client, 1, Profile, CancellationToken.None)
            );
            // The whole lookahead window (the default of 12 covers both pages) is prefetched before
            // the first page is handed to the worker, so page 1 was fetched but not uploaded.
            Assert.Equal(new[] { 0, 1 }, server.RequestedPages);
            Assert.Contains(0, server.Completed);
            Assert.DoesNotContain(1, server.Completed);
            Assert.False(File.Exists(destination));

            // Second run: only the missing page is fetched and the chapter is assembled.
            server.RequestedPages.Clear();
            var recoveringWorker = new FakeWorkerClient();
            var recovering = CreateClient(recoveringWorker);
            await recovering.RunAsync(client, 1, Profile, CancellationToken.None);

            Assert.Equal(new[] { 1 }, server.RequestedPages);
            Assert.True(File.Exists(destination));
            using ZipArchive zip = ZipFile.OpenRead(destination);
            Assert.Equal(new byte[] { 3, 2, 1 }, ReadEntry(zip, "001.webp"));
            Assert.Equal(new byte[] { 6, 5, 4 }, ReadEntry(zip, "002.webp"));
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task RunAsync_ReturnsImmediatelyWhenTheServerAlreadyCompletedTheChapter()
    {
        string directory = Directory.CreateTempSubdirectory("page_stream_done").FullName;
        try
        {
            string source = CreateSourceCbz(directory);
            string destination = Path.Combine(directory, "out.cbz");
            var server = new FakePageServer(source, destination);
            server.Completed.Add(0);
            server.Completed.Add(1);
            var client = server.CreateClient();
            var worker = new FakeWorkerClient();
            var sut = CreateClient(worker);

            await sut.RunAsync(client, 1, Profile, CancellationToken.None);

            Assert.Empty(server.RequestedPages);
            Assert.Equal(0, worker.ProcessedPages);
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task RunAsync_ReturnsCleanlyWhenTheCompleteManifestOmitsPages()
    {
        string directory = Directory.CreateTempSubdirectory("page_stream_complete").FullName;
        try
        {
            string source = CreateSourceCbz(directory);
            string destination = Path.Combine(directory, "out.cbz");
            var server = new FakePageServer(source, destination) { OmitPagesWhenComplete = true };
            server.Completed.UnionWith(server.Pages.Select(p => p.Index));
            var client = server.CreateClient();
            var worker = new FakeWorkerClient();
            var sut = CreateClient(worker);

            // The real server's complete response carries no descriptors; the client must return
            // before the "no pages" guard, not throw.
            await sut.RunAsync(client, 1, Profile, TestContext.Current.CancellationToken);

            Assert.Empty(server.RequestedPages);
            Assert.Equal(0, worker.ProcessedPages);
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task RunDetectionAsync_ReturnsCleanlyWhenTheCompleteManifestOmitsPages()
    {
        string directory = Directory.CreateTempSubdirectory("page_detect_complete").FullName;
        try
        {
            string source = CreateSourceCbz(directory);
            string destination = Path.Combine(directory, "out.cbz");
            var server = new FakePageServer(source, destination) { OmitPagesWhenComplete = true };
            server.Completed.UnionWith(server.Pages.Select(p => p.Index));
            var client = server.CreateClient();
            var sut = CreateClient(new FakeWorkerClient());

            await sut.RunDetectionAsync(client, 1, TestContext.Current.CancellationToken);

            Assert.Empty(server.RequestedPages);
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task RunAsync_KeepsSameStemmedPagesInDifferentFoldersDistinct()
    {
        string directory = Directory.CreateTempSubdirectory("page_stream_nested").FullName;
        try
        {
            string source = Path.Combine(directory, "source.cbz");
            using (ZipArchive zip = ZipFile.Open(source, ZipArchiveMode.Create))
            {
                WriteEntry(zip, "ch1/001.jpg", new byte[] { 1, 2, 3 });
                WriteEntry(zip, "ch2/001.jpg", new byte[] { 4, 5, 6 });
            }

            string destination = Path.Combine(directory, "out.cbz");
            var server = new FakePageServer(source, destination);
            var client = server.CreateClient();
            var sut = CreateClient(new FakeWorkerClient());

            await sut.RunAsync(client, 1, Profile, CancellationToken.None);

            // Both pages share the stem "001" and the local worker reverses each page's bytes. A
            // flattened local output name would upload the same (last-written) file for both.
            Assert.Equal(new byte[] { 3, 2, 1 }, server.Uploaded[0]);
            Assert.Equal(new byte[] { 6, 5, 4 }, server.Uploaded[1]);
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task RunAsync_FailsTheChapterWhenAPageCouldNotBeUpscaled()
    {
        string directory = Directory.CreateTempSubdirectory("page_stream_error").FullName;
        try
        {
            string source = CreateSourceCbz(directory);
            string destination = Path.Combine(directory, "out.cbz");
            var server = new FakePageServer(source, destination);
            var client = server.CreateClient();
            var sut = CreateClient(new FakeWorkerClient { PageStatus = UpscaleJobStatus.Error });

            // A page the engine could not upscale must not be passed through as if it were the page:
            // the whole-CBZ path fails the chapter and the streamed path now agrees, so a chapter is
            // never committed as upscaled with a stale page in it.
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                sut.RunAsync(client, 1, Profile, CancellationToken.None)
            );
            Assert.False(File.Exists(destination));
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task RunAsync_FailsWhenTheServerOmitsARequestedPage()
    {
        string directory = Directory.CreateTempSubdirectory("page_stream_omit").FullName;
        try
        {
            string source = CreateSourceCbz(directory);
            string destination = Path.Combine(directory, "out.cbz");
            var server = new FakePageServer(source, destination);
            server.OmitFromFetch.Add(1);
            var client = server.CreateClient();
            var sut = CreateClient(new FakeWorkerClient());

            // The server silently skips a page it cannot find; the client must fail the chapter
            // rather than let it hang in Processing.
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                sut.RunAsync(client, 1, Profile, CancellationToken.None)
            );
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task RunAsync_FailsWhenTheServerSubstitutesAnExtraManifestPageForARequestedOne()
    {
        // A server that drops one requested page but sends a different manifest page in its place
        // makes yielded.Count equal missingPages.Count, so a count-based guard would accept the
        // fetch and let the chapter finalize incomplete. The absent set must be computed directly.
        string directory = Directory.CreateTempSubdirectory("page_stream_swap").FullName;
        try
        {
            string source = CreateManyPageSourceCbz(directory, pageCount: 3);
            string destination = Path.Combine(directory, "out.cbz");
            var server = new FakePageServer(source, destination);
            // Page 0 is already spooled, so the client requests [1, 2]; the server drops page 2 and
            // sends page 0 (a manifest page it was not asked for) instead.
            server.Completed.Add(0);
            server.OmitFromFetch.Add(2);
            server.ExtraFetchIndexes.Add(0);
            var client = server.CreateClient();
            var sut = CreateClient(new FakeWorkerClient());

            InvalidOperationException error = await Assert.ThrowsAsync<InvalidOperationException>(
                () =>
                    sut.RunAsync(client, 1, Profile, CancellationToken.None)
            );

            Assert.Contains("did not send page(s) 2", error.Message);
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task RunAsync_FailsWhenAChunkOfAnOpenPageArrivesTwice()
    {
        // A chunk repeated while its page is still open cannot be skipped safely: appending it again
        // would assemble the page from a byte stream the server never sent, and the upscaler would
        // commit that page as a successful result. The sequence guard must fail the fetch instead, so
        // the retry re-fetches rather than the chapter silently producing a corrupt source page. (The
        // duplicate of a *completed* page is a different shape — already whole and yielded — and is
        // still skipped, which RunAsync_ATerminatingChunkSentTwice_IsSkippedRatherThanCrashed pins.)
        string directory = Directory.CreateTempSubdirectory("page_stream_dup_chunk").FullName;
        try
        {
            string source = CreateManyPageSourceCbz(directory, pageCount: 3);
            string destination = Path.Combine(directory, "out.cbz");
            var server = new FakePageServer(source, destination);
            server.RepeatFirstChunkForPage.Add(1);
            var client = server.CreateClient();
            var sut = CreateClient(new FakeWorkerClient());

            InvalidOperationException error = await Assert.ThrowsAsync<InvalidOperationException>(
                () =>
                    sut.RunAsync(client, 1, Profile, CancellationToken.None)
            );

            Assert.Contains("out of sequence", error.Message);
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task RunAsync_StopsTheChapterWhenAnUploadIsRejected()
    {
        string directory = Directory.CreateTempSubdirectory("page_stream_reject").FullName;
        try
        {
            string source = CreateManyPageSourceCbz(directory, pageCount: 100);
            string destination = Path.Combine(directory, "out.cbz");
            var server = new FakePageServer(source, destination);
            server.FailUploadForPage.Add(0);
            var client = server.CreateClient();
            var worker = new FakeWorkerClient();
            // Serialize uploads so the page 0 rejection cannot race the other upload workers
            // draining the whole chapter before the cancellation is observed.
            var sut = CreateClient(
                worker,
                scopeFactory: CreateScopeFactory(
                    workerConfig: new MangaIngestWithUpscaling.RemoteWorker.Configuration.WorkerConfig
                    {
                        ConcurrentUploads = 1,
                    }
                )
            );

            var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                sut.RunAsync(client, 1, Profile, CancellationToken.None)
            );

            // The upload loop's rejection must be surfaced (not masked by the consequential
            // cancellation) and must stop the local worker instead of upscaling the whole chapter.
            Assert.Contains("simulated rejection", error.Message);
            // Assert on the cancellation signal rather than a page count: a synchronous fake can race
            // through many tiny pages before the cancellation is observed.
            Assert.True(
                worker.Canceled,
                "Expected the upload rejection to cancel the local worker."
            );
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task RunAsync_ThrowsARestartExceptionForANonTerminalUploadRejection()
    {
        string directory = Directory.CreateTempSubdirectory("page_stream_restart").FullName;
        try
        {
            string source = CreateManyPageSourceCbz(directory, pageCount: 50);
            string destination = Path.Combine(directory, "out.cbz");
            var server = new FakePageServer(source, destination);
            server.RestartUploadForPage.Add(0);
            var client = server.CreateClient();
            var sut = CreateClient(new FakeWorkerClient());

            // A non-terminal rejection means "restart the chapter", not "fail": the worker surfaces
            // a restart exception so the caller requeues without dropping the spool.
            await Assert.ThrowsAsync<PageStreamRestartException>(() =>
                sut.RunAsync(client, 1, Profile, CancellationToken.None)
            );
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task RunAsync_WithAnOpenFetchStream_SurfacesTheRestartOverTheCancelledFetch()
    {
        // Regression: an upload failure cancels the in-flight page fetch, and grpc-dotnet reports
        // that client-side cancellation as RpcException(StatusCode.Cancelled), not as an
        // OperationCanceledException. A type-only check treated the consequential cancellation as a
        // real chapter verdict and masked the non-terminal restart the server actually reported.
        // The stream is deliberately held open before the second page so the cancellation is
        // guaranteed to hit an in-flight read (the deterministic shape of the real race), rather
        // than the fetch finishing first by luck.
        string directory = Directory.CreateTempSubdirectory("page_stream_open_fetch").FullName;
        try
        {
            string source = CreateManyPageSourceCbz(directory, pageCount: 3);
            string destination = Path.Combine(directory, "out.cbz");
            var server = new FakePageServer(source, destination) { HoldFetchAfterFirstPage = true };
            server.RestartUploadForPage.Add(0);
            var client = server.CreateClient();
            // Lookahead 1 keeps the lazy single stream: page 0 is yielded (and uploaded) before the
            // server holds the stream, which is the in-flight read the cancellation has to hit. A
            // larger window would prefetch the whole window before page 0 can be uploaded.
            var sut = CreateClient(
                new FakeWorkerClient(),
                config: new UpscalerConfig { ImageFormatConversionRules = [], PageLookahead = 1 }
            );

            var error = await Assert.ThrowsAsync<PageStreamRestartException>(() =>
                sut.RunAsync(client, 1, Profile, TestContext.Current.CancellationToken)
                    .WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken)
            );

            Assert.Contains("simulated restart", error.Message);
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task RunAsync_CapturesTheEngineIdentityForTheWholeStream()
    {
        // The identity is captured once and stamped on the manifest and every upload, so a
        // page-streamed chapter is always keyed to the identity it was manifested under. A backend
        // that genuinely changes mid-stream is handled by the abort path (see
        // RunAsync_WhenTheBackendChangesMidStream_RestartsRatherThanBlending); this pins the capture
        // itself: the manifest and every upload carry the captured identity, and the next stream
        // re-reads the provider so a backend change is not lost.
        string directory = Directory.CreateTempSubdirectory("page_stream_engine_capture").FullName;
        try
        {
            string source = CreateManyPageSourceCbz(directory, pageCount: 3);
            string destination = Path.Combine(directory, "out.cbz");
            var server = new FakePageServer(source, destination);
            var client = server.CreateClient();
            var engineIdentity = new StubEngineIdentityProvider { Upscaler = "engine-A" };
            var sut = CreateClient(
                new FakeWorkerClient(),
                scopeFactory: CreateScopeFactory(
                    workerConfig: new MangaIngestWithUpscaling.RemoteWorker.Configuration.WorkerConfig
                    {
                        ConcurrentUploads = 1,
                    }
                ),
                engineIdentity: engineIdentity
            );

            await sut.RunAsync(client, 1, Profile, TestContext.Current.CancellationToken);

            Assert.Equal("engine-A", server.ManifestEngineIdentity);
            Assert.NotEmpty(server.UploadEngineIdentities);
            Assert.All(server.UploadEngineIdentities, value => Assert.Equal("engine-A", value));

            // The next stream re-reads the provider, so a genuine backend change is not lost.
            engineIdentity.Upscaler = "engine-B";
            var secondServer = new FakePageServer(source, Path.Combine(directory, "out2.cbz"));
            var secondSut = CreateClient(new FakeWorkerClient(), engineIdentity: engineIdentity);
            await secondSut.RunAsync(
                secondServer.CreateClient(),
                1,
                Profile,
                TestContext.Current.CancellationToken
            );

            Assert.Equal("engine-B", secondServer.ManifestEngineIdentity);
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task RunAsync_WhenTheBackendChangesMidStream_RestartsRatherThanBlending()
    {
        // The capture alone is not enough: the provider deliberately re-probes a backend whose
        // resolution came from a transient probe failure, and a session rebuild mid-chapter attaches
        // whatever provider is resolved then, so a page can be produced by the new provider while
        // still being stamped with the manifest's identity — two execution providers blended into one
        // chapter. A genuine change must abort through the non-terminal restart, so the server
        // re-manifests under the new identity (resetting the spool) instead of committing the blend,
        // and no page may be uploaded carrying the new identity.
        string directory = Directory.CreateTempSubdirectory("page_stream_engine_change").FullName;
        try
        {
            string source = CreateManyPageSourceCbz(directory, pageCount: 3);
            string destination = Path.Combine(directory, "out.cbz");
            var server = new FakePageServer(source, destination);
            var engineIdentity = new StubEngineIdentityProvider { Upscaler = "engine-A" };
            // Flip the reported backend once the first page's upload has been processed. The upload
            // loop processes uploads sequentially, so the next page's identity check deterministically
            // observes the change; a per-upload read with no comparison would send "engine-B".
            server.OnUploadPage = _ => engineIdentity.Upscaler = "engine-B";
            var client = server.CreateClient();
            var sut = CreateClient(
                new FakeWorkerClient(),
                scopeFactory: CreateScopeFactory(
                    workerConfig: new MangaIngestWithUpscaling.RemoteWorker.Configuration.WorkerConfig
                    {
                        ConcurrentUploads = 1,
                    }
                ),
                engineIdentity: engineIdentity
            );

            var error = await Assert.ThrowsAsync<PageStreamRestartException>(() =>
                sut.RunAsync(client, 1, Profile, TestContext.Current.CancellationToken)
            );

            // A restart, not a permanent failure: the server keeps the spool and re-manifests.
            Assert.Equal(
                PageStreamDisposition.Retry,
                RemoteTaskProcessor.ClassifyStreamingDisposition(error)
            );
            Assert.Equal("engine-A", server.ManifestEngineIdentity);
            Assert.DoesNotContain("engine-B", server.UploadEngineIdentities);
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task RunAsync_WithAnUnexpectedFetchIndex_ThrowsARestartException()
    {
        // The server streams only the requested manifest indexes; an index it never described is a
        // protocol slip. The manifest lookup used to throw KeyNotFoundException, which fell through
        // the classifier to Permanent and made the server drop the spool of already-upscaled pages.
        // It must be a restart so those pages survive.
        string directory = Directory.CreateTempSubdirectory("page_stream_unknown_index").FullName;
        try
        {
            string source = CreateManyPageSourceCbz(directory, pageCount: 3);
            string destination = Path.Combine(directory, "out.cbz");
            var server = new FakePageServer(source, destination) { UnknownFetchIndex = 99 };
            var client = server.CreateClient();
            var sut = CreateClient(new FakeWorkerClient());

            var error = await Assert.ThrowsAsync<PageStreamRestartException>(() =>
                sut.RunAsync(client, 1, Profile, TestContext.Current.CancellationToken)
            );

            Assert.Contains("not in the manifest", error.Message);
            Assert.Equal(
                PageStreamDisposition.Retry,
                RemoteTaskProcessor.ClassifyStreamingDisposition(error)
            );
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task RunAsync_ThrowsWhenASourcePageIsEmpty()
    {
        string directory = Directory.CreateTempSubdirectory("page_stream_empty").FullName;
        try
        {
            string source = CreateManyPageSourceCbz(directory, pageCount: 3);
            string destination = Path.Combine(directory, "out.cbz");
            var server = new FakePageServer(source, destination);
            server.EmptyFetchForPage.Add(0);
            var client = server.CreateClient();
            var sut = CreateClient(new FakeWorkerClient());

            // A 0-byte source entry must fail loudly instead of being treated as a fetched page: the
            // detection path would "inspect" an empty file, swallow the decode failure and finalize
            // the chapter without ever looking at the page.
            InvalidOperationException error = await Assert.ThrowsAsync<InvalidOperationException>(
                () =>
                    sut.RunAsync(client, 1, Profile, CancellationToken.None)
            );
            Assert.Contains("with no data", error.Message);
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task RunAsync_ATerminatingChunkSentTwice_IsSkippedRatherThanCrashed()
    {
        string directory = Directory.CreateTempSubdirectory("page_stream_duplicate").FullName;
        try
        {
            string source = CreateManyPageSourceCbz(directory, pageCount: 3);
            string destination = Path.Combine(directory, "out.cbz");
            var server = new FakePageServer(source, destination);
            server.DuplicateLastChunkForPage.Add(0);
            var client = server.CreateClient();
            var worker = new FakeWorkerClient();
            var sut = CreateClient(worker);

            // This server never sends a duplicate (GetPages iterates distinct indexes), but a
            // protocol slip has to be skipped, not turned into a NullReferenceException out of
            // the page writer: the duplicate arrives after its IsLast chunk already closed the
            // file, and the NRE escalated as a permanent failure dropped the spool of
            // already-fetched pages. The duplicate is skipped; every page still completes.
            await sut.RunAsync(client, 1, Profile, TestContext.Current.CancellationToken);

            Assert.Equal(3, worker.ProcessedPages);
            Assert.True(File.Exists(destination));
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task RunAsync_SurfacesATerminalUploadFailureOverATransientChapterCrash()
    {
        string directory = Directory.CreateTempSubdirectory("page_stream_precedence").FullName;
        try
        {
            string source = CreateManyPageSourceCbz(directory, pageCount: 50);
            string destination = Path.Combine(directory, "out.cbz");
            var server = new FakePageServer(source, destination);
            server.FailUploadForPage.Add(0);
            var client = server.CreateClient();
            // The worker fails right after page 0 (an infrastructure-grade failure) while that
            // page's upload is rejected terminally.
            var worker = new FakeWorkerClient
            {
                DropAfterPages = 1,
                DropException = new IOException("simulated crash"),
            };
            var sut = CreateClient(worker);

            var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                sut.RunAsync(client, 1, Profile, CancellationToken.None)
            );

            // The permanent upload rejection must win over the (transient) crash, or the task would
            // requeue forever with the spool intact instead of being reported.
            Assert.Contains("simulated rejection", error.Message);
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task RunAsync_SurfacesTheUploadFailureWhenCancellingASiblingInline()
    {
        // Regression: a worker that fails cancels loopCts, and that cancellation can run a sibling
        // worker's continuation inline while it is parked in its cancellation-aware chunk write.
        // The sibling then faults with OperationCanceledException before the failing worker
        // rethrows, and Task.WhenAll picked that first completed fault, so RunAsync surfaced a
        // cancellation that RemoteTaskProcessor treats as a normal interruption and the server's
        // terminal rejection was lost. The real upload failure must win over the sibling's
        // consequential cancellation.
        string directory = Directory.CreateTempSubdirectory("page_stream_inline_cancel").FullName;
        try
        {
            string source = CreateSourceCbz(directory);
            string destination = Path.Combine(directory, "out.cbz");
            var server = new FakePageServer(source, destination)
            {
                BlockUploads = true,
                HoldUploadWriteForPage = 1,
            };
            server.FailUploadForPage.Add(0);
            var client = server.CreateClient();
            var sut = CreateClient(
                new FakeWorkerClient(),
                scopeFactory: CreateScopeFactory(
                    workerConfig: new MangaIngestWithUpscaling.RemoteWorker.Configuration.WorkerConfig
                    {
                        ConcurrentUploads = 2,
                    }
                )
            );

            Task run = sut.RunAsync(client, 1, Profile, TestContext.Current.CancellationToken);
            // Page 0 is parked in CompleteAsync (rejection not yet produced) and page 1 is parked
            // in its cancellation-aware chunk write. Releasing page 0 deterministically makes the
            // rejection cancel page 1's write before the rejection itself is rethrown.
            await server.FirstUploadStarted.Task.WaitAsync(
                TimeSpan.FromSeconds(30),
                TestContext.Current.CancellationToken
            );
            await server.UploadWriteHeld.Task.WaitAsync(
                TimeSpan.FromSeconds(30),
                TestContext.Current.CancellationToken
            );
            server.ReleaseUploads.TrySetResult();

            InvalidOperationException error = await Assert.ThrowsAsync<InvalidOperationException>(
                () =>
                    run.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken)
            );

            Assert.Contains("simulated rejection", error.Message);
            Assert.Equal(
                PageStreamDisposition.Terminal,
                RemoteTaskProcessor.ClassifyStreamingDisposition(error)
            );
            Assert.Empty(server.Uploaded);
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task RunAsync_PausesTheWorkerWhenTheUploadBacklogIsFull()
    {
        string directory = Directory.CreateTempSubdirectory("page_stream_backlog").FullName;
        try
        {
            const int pageCount = 20;
            string source = CreateManyPageSourceCbz(directory, pageCount);
            string destination = Path.Combine(directory, "out.cbz");
            var server = new FakePageServer(source, destination) { BlockUploads = true };
            var client = server.CreateClient();
            var worker = new FakeWorkerClient();
            var sut = CreateClient(worker);

            Task run = sut.RunAsync(client, 1, Profile, TestContext.Current.CancellationToken);

            // The first upload is held in flight, so the worker must fill the bounded backlog and then
            // block rather than racing through the whole chapter.
            await server.FirstUploadStarted.Task.WaitAsync(
                TimeSpan.FromSeconds(30),
                TestContext.Current.CancellationToken
            );
            await WaitUntilAsync(
                () => worker.ProcessedPages >= 8,
                TestContext.Current.CancellationToken
            );
            await Task.Delay(200, TestContext.Current.CancellationToken);
            Assert.True(
                worker.ProcessedPages <= 8,
                $"Expected at most 8 pages finished while uploads are blocked, saw {worker.ProcessedPages}."
            );

            server.ReleaseUploads.TrySetResult();
            await run;

            Assert.Equal(pageCount, worker.ProcessedPages);
            Assert.True(File.Exists(destination));
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task RunDetectionAsync_ResumesWithoutReDetectingCompletedPagesAfterADrop()
    {
        string directory = Directory.CreateTempSubdirectory("page_detect_resume").FullName;
        try
        {
            string source = CreateSourceCbz(directory);
            string destination = Path.Combine(directory, "out.cbz");
            var server = new FakePageServer(source, destination)
            {
                ManifestTaskType = TaskType.SplitDetection,
            };
            var client = server.CreateClient();

            int detectionCalls = 0;
            var detection = Substitute.For<ISplitDetectionService>();
            detection
                .DetectSplitsAsync(
                    Arg.Any<string>(),
                    Arg.Any<IProgress<UpscaleProgress>?>(),
                    Arg.Any<CancellationToken>()
                )
                .Returns(async ci =>
                {
                    detectionCalls++;
                    if (detectionCalls == 2)
                    {
                        // Wait for page 0's detection upload to complete before simulating the drop,
                        // so the test pins that page 0 was uploaded rather than racing the uploader.
                        await server.FirstDetectionUpload.Task.WaitAsync(
                            TimeSpan.FromSeconds(30),
                            ci.ArgAt<CancellationToken>(2)
                        );
                        throw new InvalidOperationException("simulated detection drop");
                    }

                    return new List<SplitDetectionResult>
                    {
                        new() { ImagePath = ci.Arg<string>(), Count = 0 },
                    };
                });

            var sut = CreateClient(new FakeWorkerClient(), CreateDetectionScopeFactory(detection));
            await Assert.ThrowsAnyAsync<Exception>(() =>
                sut.RunDetectionAsync(client, 1, TestContext.Current.CancellationToken)
            );

            // Page 0 was detected and uploaded before the drop; page 1 was not.
            Assert.Contains(0, server.Completed);
            Assert.DoesNotContain(1, server.Completed);

            // The retry resumes at the missing page instead of re-detecting the completed one.
            server.RequestedPages.Clear();
            var recovering = CreateClient(
                new FakeWorkerClient(),
                CreateDetectionScopeFactory(detection)
            );
            await recovering.RunDetectionAsync(client, 1, TestContext.Current.CancellationToken);

            Assert.Equal(new[] { 1 }, server.RequestedPages);
            Assert.Contains(1, server.Completed);
            Assert.Equal(3, detectionCalls);
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task RunDetectionAsync_ReleasesTheCachedSessionAtTheChapterBoundary()
    {
        // Detection caches its session in the same shared OnnxSessionFactory as upscaling, but
        // RunDetectionAsync only deleted its work directory. With MaxCachedSessions == 1 the detector
        // session and its execution-provider arena therefore stayed resident until the next inference
        // of any kind, so an idle worker kept that VRAM and a following upscale planned its budget
        // against a device that still held it. Mirror the upscale path's chapter-boundary release.
        string directory = Directory.CreateTempSubdirectory("page_detect_release").FullName;
        try
        {
            string source = CreateSourceCbz(directory);
            string destination = Path.Combine(directory, "out.cbz");
            var server = new FakePageServer(source, destination)
            {
                ManifestTaskType = TaskType.SplitDetection,
            };
            var client = server.CreateClient();

            var detection = Substitute.For<ISplitDetectionService>();
            detection
                .DetectSplitsAsync(
                    Arg.Any<string>(),
                    Arg.Any<IProgress<UpscaleProgress>?>(),
                    Arg.Any<CancellationToken>()
                )
                .Returns(ci => new List<SplitDetectionResult>
                {
                    new() { ImagePath = ci.Arg<string>(), Count = 0 },
                });

            var worker = new FakeWorkerClient();
            var sut = CreateClient(worker, CreateDetectionScopeFactory(detection));

            await sut.RunDetectionAsync(client, 1, TestContext.Current.CancellationToken);

            Assert.Equal(1, worker.ReleaseGpuCacheCalls);
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task RunAsync_RestrictsTheWorkDirectoriesToTheCurrentUser()
    {
        // The streamed source pages and their upscaled output are private chapter content; the work,
        // source and output directories must not be world-readable under a typical umask.
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        string directory = Directory.CreateTempSubdirectory("page_stream_permissions").FullName;
        try
        {
            string source = CreateSourceCbz(directory);
            string destination = Path.Combine(directory, "out.cbz");
            var server = new FakePageServer(source, destination);
            var client = server.CreateClient();

            UnixFileMode? workMode = null;
            UnixFileMode? sourceMode = null;
            UnixFileMode? outputMode = null;
            var worker = Substitute.For<IMangaJaNaiWorkerClient>();
            worker
                .RunChapterAsync(
                    Arg.Any<ChapterJobRequest>(),
                    Arg.Any<IAsyncEnumerable<ChapterPage>>(),
                    Arg.Any<IProgress<UpscaleProgress>?>(),
                    Arg.Any<Action<UpscaleJobFile>>(),
                    Arg.Any<CancellationToken>(),
                    Arg.Any<TimeSpan?>()
                )
                .Returns(async ci =>
                {
                    // Capture the modes while the directories still exist: the client tears them down
                    // in its finally once the chapter returns.
                    string outputDirectory = ci.ArgAt<ChapterJobRequest>(0).OutputFolder;
                    workMode = TryGetUnixFileMode(Path.GetDirectoryName(outputDirectory)!);
                    outputMode = TryGetUnixFileMode(outputDirectory);
                    await foreach (ChapterPage page in ci.ArgAt<IAsyncEnumerable<ChapterPage>>(1))
                    {
                        sourceMode ??= TryGetUnixFileMode(Path.GetDirectoryName(page.Path)!);
                    }

                    return new UpscaleJobResult("chapter", "ok", new List<UpscaleJobFile>(), 0);
                });

            await CreateClient(worker)
                .RunAsync(client, 1, Profile, TestContext.Current.CancellationToken);

            UnixFileMode ownerOnly =
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
            Assert.NotNull(workMode);
            Assert.NotNull(sourceMode);
            Assert.NotNull(outputMode);
            Assert.Equal(ownerOnly, workMode!.Value);
            Assert.Equal(ownerOnly, sourceMode!.Value);
            Assert.Equal(ownerOnly, outputMode!.Value);
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task RunDetectionAsync_RestrictsTheSourceDirectoryToTheCurrentUser()
    {
        // Detection also fetches the chapter's private page bytes into a work directory; that
        // directory must not be world-readable under a typical umask.
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        string directory = Directory.CreateTempSubdirectory("page_detect_permissions").FullName;
        try
        {
            string source = CreateSourceCbz(directory);
            string destination = Path.Combine(directory, "out.cbz");
            var server = new FakePageServer(source, destination)
            {
                ManifestTaskType = TaskType.SplitDetection,
            };
            var client = server.CreateClient();

            UnixFileMode? sourceMode = null;
            var detection = Substitute.For<ISplitDetectionService>();
            detection
                .DetectSplitsAsync(
                    Arg.Any<string>(),
                    Arg.Any<IProgress<UpscaleProgress>?>(),
                    Arg.Any<CancellationToken>()
                )
                .Returns(ci =>
                {
                    sourceMode ??= TryGetUnixFileMode(Path.GetDirectoryName(ci.ArgAt<string>(0))!);
                    return new List<SplitDetectionResult>
                    {
                        new() { ImagePath = ci.Arg<string>(), Count = 0 },
                    };
                });

            var sut = CreateClient(new FakeWorkerClient(), CreateDetectionScopeFactory(detection));
            await sut.RunDetectionAsync(client, 1, TestContext.Current.CancellationToken);

            UnixFileMode ownerOnly =
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
            Assert.NotNull(sourceMode);
            Assert.Equal(ownerOnly, sourceMode!.Value);
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    /// <summary>
    /// Reads a path's Unix mode, or null on Windows where the mode is not meaningful. The platform
    /// guard lives here (not in the tests' callbacks) because the analyzer does not see the tests'
    /// enclosing <c>OperatingSystem.IsWindows()</c> early return through a delegate body.
    /// </summary>
    private static UnixFileMode? TryGetUnixFileMode(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            return null;
        }

        return File.GetUnixFileMode(path);
    }

    private static async Task WaitUntilAsync(
        Func<bool> condition,
        CancellationToken cancellationToken
    )
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        while (!condition())
        {
            await Task.Delay(10, timeout.Token);
        }
    }

    private const string EngineIdentityValue = "test-engine";

    private sealed class StubEngineIdentityProvider : IEngineIdentityProvider
    {
        public string Upscaler { get; set; } = EngineIdentityValue;
        public string Detector => EngineIdentityValue;
    }

    /// <summary>
    /// Implements only the legacy preprocessing method: the interface's default metadata overload
    /// forwards to it and reports no metadata, so the client must fall back to a header read.
    /// </summary>
    private sealed class LegacyMetadataNullResizeService : IImageResizeService
    {
        public Task<TempResizedCbz> CreateResizedTempCbzAsync(
            string inputCbzPath,
            int maxDimension,
            CancellationToken cancellationToken
        ) => throw new NotSupportedException();

        public Task<TempResizedCbz> CreatePreprocessedTempCbzAsync(
            string inputCbzPath,
            ImagePreprocessingOptions options,
            CancellationToken cancellationToken
        ) => throw new NotSupportedException();

        public void CleanupTempFile(string tempFilePath) { }

        public Task<long> GetMaxPixelCountFromCbzAsync(
            string cbzPath,
            CancellationToken cancellationToken
        ) => Task.FromResult(0L);

        public Task<string> PreprocessImageInPlaceAsync(
            string imagePath,
            ImagePreprocessingOptions options,
            CancellationToken cancellationToken
        ) => Task.FromResult(imagePath);

        public void VerifyReady() { }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task RunAsync_PreprocessesFetchedPagesWhenEnabled()
    {
        string directory = Directory.CreateTempSubdirectory("page_stream_preprocess").FullName;
        try
        {
            string source = CreateSourceCbz(directory);
            string destination = Path.Combine(directory, "out.cbz");
            var server = new FakePageServer(source, destination);
            var client = server.CreateClient();
            var resize = Substitute.For<IImageResizeService>();
            var sut = CreateClient(
                new FakeWorkerClient(),
                CreateScopeFactory(resize),
                new UpscalerConfig()
            );

            await sut.RunAsync(client, 1, Profile, CancellationToken.None);

            // Both fetched pages must be preprocessed so a streamed chapter matches the whole-CBZ
            // path, which preprocesses the archive before upscaling.
            await resize
                .Received(2)
                .PreprocessImageInPlaceWithMetadataAsync(
                    Arg.Any<string>(),
                    Arg.Any<ImagePreprocessingOptions>(),
                    Arg.Any<CancellationToken>()
                );
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task RunAsync_WhenPreprocessingConvertsTheFormat_UsesTheConvertedPathForThePage()
    {
        // Regression: PreprocessImageInPlaceWithMetadataAsync returns the path of the preprocessed
        // page, and when a format conversion changes the extension it moves the converted file next
        // to the original under the CONVERTED name and deletes the original. FetchPagesAsync used
        // to discard that return value and yield the original path, so with a conversion in effect
        // (the default PNG -> JPG rules) the engine was handed a path to a file preprocessing had
        // already deleted.
        // Every converted page failed with FileNotFoundException and the chapter could never stream.
        string directory = Directory.CreateTempSubdirectory("page_stream_conversion").FullName;
        try
        {
            // A .png source page: the default nets a PNG -> JPG conversion whenever the extension
            // changes, which is exactly the case that used to break.
            string source = Path.Combine(directory, "source.cbz");
            using (ZipArchive zip = ZipFile.Open(source, ZipArchiveMode.Create))
            {
                WriteEntry(zip, "001.png", new byte[] { 1, 2, 3 });
            }

            string destination = Path.Combine(directory, "out.cbz");
            var server = new FakePageServer(source, destination);
            var client = server.CreateClient();
            var worker = new FakeWorkerClient();

            // Mirror the real service's contract: honour the conversion rule carried in the options,
            // write the converted file under its new name, delete the original, and report the new
            // path. Driving this off the received options also pins that the default PNG -> JPG rule
            // is what reached the service.
            byte[] jpegBytes = [0xFF, 0xD8, 0xFF, 0xE0, 0x10, 0x20, 0x30];
            var resize = Substitute.For<IImageResizeService>();
            resize
                .PreprocessImageInPlaceWithMetadataAsync(
                    Arg.Any<string>(),
                    Arg.Any<ImagePreprocessingOptions>(),
                    Arg.Any<CancellationToken>()
                )
                .Returns(ci =>
                {
                    string input = ci.ArgAt<string>(0);
                    ImagePreprocessingOptions options = ci.ArgAt<ImagePreprocessingOptions>(1);
                    string extension = Path.GetExtension(input).ToLowerInvariant();
                    ImageFormatConversionRule? rule = options.FormatConversionRules.FirstOrDefault(
                        r => r.FromFormat.Equals(extension, StringComparison.OrdinalIgnoreCase)
                    );
                    if (rule is null)
                    {
                        return Task.FromResult(new PreprocessedImageResult(input, null));
                    }

                    string converted = Path.Combine(
                        Path.GetDirectoryName(input)!,
                        Path.GetFileNameWithoutExtension(input)
                            + (rule.ToFormat.StartsWith('.') ? rule.ToFormat : "." + rule.ToFormat)
                    );
                    File.WriteAllBytes(converted, jpegBytes);
                    File.Delete(input);
                    return Task.FromResult(new PreprocessedImageResult(converted, null));
                });

            var sut = CreateClient(worker, CreateScopeFactory(resize), new UpscalerConfig());

            await sut.RunAsync(client, 1, Profile, TestContext.Current.CancellationToken);

            ChapterPage page = Assert.Single(worker.SeenPages);
            // The index key is the worker page name the engine echoes back via OnPageDone, so it must
            // stay the pre-conversion name even though the on-disk file was renamed to .jpg.
            Assert.Equal("00000.png", page.Name);
            Assert.EndsWith(".jpg", page.Path);
            Assert.NotEqual(Path.ChangeExtension(page.Path, ".png"), page.Path);

            // The bytes read at that path are the converted JPEG, not the deleted original.
            byte[] bytes = worker.SeenPageBytes[0];
            Assert.Equal(jpegBytes, bytes);
            Assert.Equal(0xFF, bytes[0]);
            Assert.Equal(0xD8, bytes[1]);
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task RunAsync_WithAFormatConversion_DeletesTheConvertedPageWhenDone()
    {
        // The fetch yields the converted path, not the pre-conversion worker name. Deleting the
        // reconstructed pre-conversion name pointed at the file preprocessing had already removed
        // and left the converted copy in the source directory until the whole work directory was
        // torn down — a second copy of every page for a conversion-enabled chapter. OnPageDone must
        // delete the path the fetch actually yielded.
        string directory = Directory
            .CreateTempSubdirectory("page_stream_conversion_cleanup")
            .FullName;
        try
        {
            string source = Path.Combine(directory, "source.cbz");
            using (ZipArchive zip = ZipFile.Open(source, ZipArchiveMode.Create))
            {
                WriteEntry(zip, "001.png", new byte[] { 1, 2, 3 });
            }

            string destination = Path.Combine(directory, "out.cbz");
            var server = new FakePageServer(source, destination);
            var client = server.CreateClient();

            // Mirror the real service's conversion: write the converted file under its new name,
            // delete the original, and report the converted path.
            var resize = Substitute.For<IImageResizeService>();
            resize
                .PreprocessImageInPlaceWithMetadataAsync(
                    Arg.Any<string>(),
                    Arg.Any<ImagePreprocessingOptions>(),
                    Arg.Any<CancellationToken>()
                )
                .Returns(ci =>
                {
                    string input = ci.ArgAt<string>(0);
                    string converted = Path.ChangeExtension(input, ".jpg");
                    File.WriteAllBytes(converted, [0xFF, 0xD8, 0xFF]);
                    File.Delete(input);
                    return Task.FromResult(new PreprocessedImageResult(converted, null));
                });

            var existenceAfterDone = new List<(string Path, bool Exists)>();
            var worker = new FakeWorkerClient
            {
                AfterPageDone = page => existenceAfterDone.Add((page.Path, File.Exists(page.Path))),
            };
            var sut = CreateClient(worker, CreateScopeFactory(resize), new UpscalerConfig());

            await sut.RunAsync(client, 1, Profile, TestContext.Current.CancellationToken);

            (string path, bool exists) = Assert.Single(existenceAfterDone);
            Assert.EndsWith(".jpg", path);
            Assert.False(
                exists,
                "The converted page must be deleted once the page is reported done, not left until the work directory is torn down."
            );
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Theory]
    [Trait("Category", "Unit")]
    [InlineData(20_000_000L, 20.0)] // 20 MP × 1 min base exceeds the 15 min floor
    [InlineData(4_000_000L, 15.0)] // 4 MP × 1 min is under the floor, so the floor applies
    public async Task RunAsync_ScalesTheInactivityTimeoutByTheLargestPage(
        long maxPagePixels,
        double expectedMinutes
    )
    {
        // The server owns the source's largest page and reports it in the manifest, so the worker
        // can scale its inactivity kill the same way the whole-CBZ path does. Pinning the value the
        // worker hands the local chapter runner keeps the two paths from drifting apart.
        string directory = Directory.CreateTempSubdirectory("page_stream_timeout").FullName;
        try
        {
            string source = CreateSourceCbz(directory);
            string destination = Path.Combine(directory, "out.cbz");
            var server = new FakePageServer(source, destination) { MaxPagePixels = maxPagePixels };
            var client = server.CreateClient();
            var worker = new FakeWorkerClient();
            var sut = CreateClient(
                worker,
                config: new UpscalerConfig
                {
                    ImageFormatConversionRules = [],
                    UpscaleTimeout = TimeSpan.FromMinutes(1),
                }
            );

            await sut.RunAsync(client, 1, Profile, TestContext.Current.CancellationToken);

            Assert.NotNull(worker.LastTimeout);
            Assert.Equal(expectedMinutes, worker.LastTimeout!.Value.TotalMinutes, precision: 2);
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task RunAsync_DisablesTheInactivityTimeoutWhenConfiguredNonPositive()
    {
        // A non-positive UpscaleTimeout disables the inactivity kill on both paths, so the worker
        // must pass no timeout at all rather than a zero/negative one.
        string directory = Directory.CreateTempSubdirectory("page_stream_notimeout").FullName;
        try
        {
            string source = CreateSourceCbz(directory);
            string destination = Path.Combine(directory, "out.cbz");
            var server = new FakePageServer(source, destination) { MaxPagePixels = 20_000_000 };
            var client = server.CreateClient();
            var worker = new FakeWorkerClient();
            var sut = CreateClient(
                worker,
                config: new UpscalerConfig
                {
                    ImageFormatConversionRules = [],
                    UpscaleTimeout = TimeSpan.Zero,
                }
            );

            await sut.RunAsync(client, 1, Profile, TestContext.Current.CancellationToken);

            Assert.Null(worker.LastTimeout);
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task RunAsync_WithLookahead_FetchesMissingPagesInBoundedWindows()
    {
        string directory = Directory.CreateTempSubdirectory("page_stream_windows").FullName;
        try
        {
            string source = CreateManyPageSourceCbz(directory, pageCount: 5);
            string destination = Path.Combine(directory, "out.cbz");
            var server = new FakePageServer(source, destination);
            var client = server.CreateClient();
            var worker = new FakeWorkerClient();
            var sut = CreateClient(
                worker,
                config: new UpscalerConfig { ImageFormatConversionRules = [], PageLookahead = 2 }
            );

            await sut.RunAsync(client, 1, Profile, TestContext.Current.CancellationToken);

            Assert.Equal(3, server.PageRequests.Count);
            Assert.Equal(new[] { 0, 1 }, server.PageRequests[0]);
            Assert.Equal(new[] { 2, 3 }, server.PageRequests[1]);
            Assert.Equal(new[] { 4 }, server.PageRequests[2]);
            Assert.Equal(new[] { 0, 1, 2, 3, 4 }, worker.SeenPages.Select(p => p.Index));
            Assert.Equal(new[] { 0, 1, 2, 3, 4 }, server.Uploaded.Keys.Order());
            Assert.True(File.Exists(destination));
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task RunAsync_WithLookaheadAfterAResume_FetchesOnlyMissingPagesInWindows()
    {
        string directory = Directory.CreateTempSubdirectory("page_stream_resume_windows").FullName;
        try
        {
            string source = CreateManyPageSourceCbz(directory, pageCount: 5);
            string destination = Path.Combine(directory, "out.cbz");
            var server = new FakePageServer(source, destination);
            server.Completed.Add(0);
            server.Completed.Add(1);
            var client = server.CreateClient();
            var worker = new FakeWorkerClient();
            var sut = CreateClient(
                worker,
                config: new UpscalerConfig { ImageFormatConversionRules = [], PageLookahead = 2 }
            );

            await sut.RunAsync(client, 1, Profile, TestContext.Current.CancellationToken);

            Assert.Equal(2, server.PageRequests.Count);
            Assert.Equal(new[] { 2, 3 }, server.PageRequests[0]);
            Assert.Equal(new[] { 4 }, server.PageRequests[1]);
            Assert.Equal(new[] { 2, 3, 4 }, worker.SeenPages.Select(p => p.Index));
            Assert.Equal(new[] { 2, 3, 4 }, server.Uploaded.Keys.Order());
            Assert.True(File.Exists(destination));
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task RunAsync_WithGroupingEnabled_ReordersPagesWithinEachWindowByMetadata()
    {
        string directory = Directory.CreateTempSubdirectory("page_stream_grouping").FullName;
        try
        {
            // Five grayscale PNG pages: 0/2/3 share a 100x100 shape, 1 and 4 share 200x200. With a
            // window of 4 the first window plans as [0,2,3,1]; page 4 shares page 1's key but is in
            // the next window, so it is not pulled back across the window boundary. The processing
            // service is the legacy interface implementation, whose metadata overload reports null,
            // so this also pins the header-only fallback.
            string source = CreateGrayscalePagesCbz(
                directory,
                (100, 100),
                (200, 200),
                (100, 100),
                (100, 100),
                (200, 200)
            );
            string destination = Path.Combine(directory, "out.cbz");
            var server = new FakePageServer(source, destination);
            var client = server.CreateClient();
            var worker = new FakeWorkerClient();
            var sut = CreateClient(
                worker,
                CreateScopeFactory(new LegacyMetadataNullResizeService()),
                config: new UpscalerConfig { ImageFormatConversionRules = [], PageLookahead = 4 }
            );

            await sut.RunAsync(client, 1, Profile, TestContext.Current.CancellationToken);

            Assert.Equal(2, server.PageRequests.Count);
            Assert.Equal(new[] { 0, 1, 2, 3 }, server.PageRequests[0]);
            Assert.Equal(new[] { 4 }, server.PageRequests[1]);
            Assert.Equal(new[] { 0, 2, 3, 1, 4 }, worker.SeenPages.Select(p => p.Index));
            Assert.Equal(5, server.Uploaded.Count);
            Assert.True(File.Exists(destination));
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task RunAsync_WithLegacyServer_KeepsSequentialStreamAndEmptyAttemptId()
    {
        string directory = Directory.CreateTempSubdirectory("page_stream_legacy_server").FullName;
        try
        {
            // The same shape mix grouping would reorder with lookahead 3: page 1 is a different
            // shape, so a durable server would plan [0,2,1,3]. An old server that advertises no
            // durable spool/attempt id must keep the legacy single sequential stream in manifest
            // order and send an empty attempt id.
            string source = CreateGrayscalePagesCbz(
                directory,
                (100, 100),
                (200, 200),
                (100, 100),
                (100, 100)
            );
            string destination = Path.Combine(directory, "out.cbz");
            var server = new FakePageServer(source, destination)
            {
                DurableSpool = false,
                AttemptId = string.Empty,
            };
            var client = server.CreateClient();
            var worker = new FakeWorkerClient();
            var sut = CreateClient(
                worker,
                config: new UpscalerConfig
                {
                    ImageFormatConversionRules = [],
                    PageGrouping = true,
                    PageLookahead = 3,
                }
            );

            await sut.RunAsync(client, 1, Profile, TestContext.Current.CancellationToken);

            Assert.Single(server.PageRequests);
            Assert.Equal(new[] { 0, 1, 2, 3 }, server.PageRequests[0]);
            Assert.Equal(new[] { 0, 1, 2, 3 }, worker.SeenPages.Select(p => p.Index));
            Assert.Equal(4, server.Uploaded.Count);
            Assert.NotEmpty(server.UploadChunkAttemptIds);
            Assert.All(server.UploadChunkAttemptIds, value => Assert.Equal(string.Empty, value));
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task RunAsync_WithNegotiatedDurableSpoolCapability_UsesWindowedGrouping()
    {
        string directory = Directory.CreateTempSubdirectory("page_stream_capability").FullName;
        try
        {
            // Manifest flag stays false (as if an older manifest shape), but the CheckConnection
            // negotiation advertised DurableSpool. The negotiated capability is what lets the
            // worker use windowed grouping without the manifest flag.
            ServerCapabilities.Reset();
            try
            {
                ServerCapabilities.Negotiate((int)UpscalingCapabilities.DurableSpool);

                string source = CreateGrayscalePagesCbz(
                    directory,
                    (100, 100),
                    (200, 200),
                    (100, 100),
                    (100, 100)
                );
                string destination = Path.Combine(directory, "out.cbz");
                var server = new FakePageServer(source, destination)
                {
                    DurableSpool = false,
                    AttemptId = "attempt-negotiated",
                };
                var client = server.CreateClient();
                var worker = new FakeWorkerClient();
                var sut = CreateClient(
                    worker,
                    config: new UpscalerConfig
                    {
                        ImageFormatConversionRules = [],
                        PageGrouping = true,
                        PageLookahead = 3,
                    }
                );

                await sut.RunAsync(client, 1, Profile, TestContext.Current.CancellationToken);

                Assert.Equal(2, server.PageRequests.Count);
                Assert.Equal(new[] { 0, 1, 2 }, server.PageRequests[0]);
                Assert.Equal(new[] { 3 }, server.PageRequests[1]);
                Assert.Equal(new[] { 0, 2, 1, 3 }, worker.SeenPages.Select(p => p.Index));
                Assert.Equal(4, server.Uploaded.Count);
                Assert.All(server.UploadChunkAttemptIds, value =>
                    Assert.Equal("attempt-negotiated", value)
                );
            }
            finally
            {
                ServerCapabilities.Reset();
            }
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task RunAsync_WithPageUpscaleMetadataCapability_SendsMetadataOnTheFinalChunkOnly()
    {
        string directory = Directory.CreateTempSubdirectory("page_stream_page_metadata").FullName;
        try
        {
            ServerCapabilities.Reset();
            try
            {
                ServerCapabilities.Negotiate((int)UpscalingCapabilities.PageUpscaleMetadata);

                string source = CreateSourceCbz(directory);
                string destination = Path.Combine(directory, "out.cbz");
                var server = new FakePageServer(source, destination);
                var client = server.CreateClient();
                var sut = CreateClient(new FakeWorkerClient());

                await sut.RunAsync(client, 1, Profile, TestContext.Current.CancellationToken);

                // Exactly one chunk per page carries metadata: the final one. A data chunk carrying
                // it would commit metadata for bytes the server has not fully received yet.
                Assert.Equal(2, server.Uploaded.Count);
                Assert.Equal(2, server.ChunksCarryingMetadata);
                Assert.Equal(2, server.UploadMetadataByPage.Count);
                foreach (
                    (
                        int pageIndex,
                        ProtoPageUpscaleMetadata metadata
                    ) in server.UploadMetadataByPage
                )
                {
                    // The fake engine captured nothing, so the page degrades to the facts this run
                    // knows: its manifest index, the worker as the producing side, the build version,
                    // the completion instant and the manifest's entry names.
                    Assert.Equal(pageIndex, metadata.PageIndex);
                    Assert.Equal(PageUpscaleExecutionSide.Worker, metadata.ExecutionSide);
                    Assert.NotEmpty(metadata.UpscalerVersion);
                    Assert.True(metadata.HasUpscaledAtUnixMs);
                    Assert.True(metadata.UpscaledAtUnixMs > 0);
                    Assert.Equal(pageIndex == 0 ? "001.jpg" : "002.jpg", metadata.SourceEntryName);
                    Assert.Equal(
                        pageIndex == 0 ? "001.webp" : "002.webp",
                        metadata.OutputEntryName
                    );
                    // Nothing was captured, so the encoding snapshot stays absent on the wire.
                    Assert.False(metadata.HasCompressionFormat);
                    Assert.False(metadata.HasQuality);
                }
            }
            finally
            {
                ServerCapabilities.Reset();
            }
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task RunAsync_WithoutPageUpscaleMetadataCapability_OmitsMetadataEntirely()
    {
        string directory = Directory
            .CreateTempSubdirectory("page_stream_page_metadata_legacy")
            .FullName;
        try
        {
            // An old server negotiates nothing (0): the wire shape must stay exactly as before —
            // no chunk carries the metadata field, even though the client built one.
            ServerCapabilities.Reset();
            try
            {
                string source = CreateSourceCbz(directory);
                string destination = Path.Combine(directory, "out.cbz");
                var server = new FakePageServer(source, destination);
                var client = server.CreateClient();
                var sut = CreateClient(new FakeWorkerClient());

                await sut.RunAsync(client, 1, Profile, TestContext.Current.CancellationToken);

                Assert.Equal(2, server.Uploaded.Count);
                Assert.Equal(0, server.ChunksCarryingMetadata);
                Assert.Empty(server.UploadMetadataByPage);
            }
            finally
            {
                ServerCapabilities.Reset();
            }
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task RunAsync_WithPageUpscaleMetadataCapability_PreservesEngineMetadata()
    {
        string directory = Directory
            .CreateTempSubdirectory("page_stream_page_metadata_engine")
            .FullName;
        try
        {
            ServerCapabilities.Reset();
            try
            {
                ServerCapabilities.Negotiate((int)UpscalingCapabilities.PageUpscaleMetadata);

                // The engine's record carries everything but the facts only this run knows: a wrong
                // page index, an unknown side and no timestamp. The client must stamp the manifest
                // index, force the worker side and fall back to now, keep the engine's fields and
                // reduce the model file name (a path here) to its base name.
                SharedPageUpscaleMetadata engineMetadata = new()
                {
                    PageIndex = 99,
                    Model = UpscaleModel.MangaJaNai2x1200pV1Esrgan70k,
                    ModelFileName = @"models\sub\MangaJaNai2x1200pV1Esrgan70k.onnx",
                    UpscalerVersion = "9.9.9-test",
                    ExecutionSide = UpscaleExecutionSide.Unknown,
                    UpscaledAtUtc = null,
                    OriginalWidth = 1000,
                    OriginalHeight = 1500,
                    PreprocessedWidth = 1000,
                    PreprocessedHeight = 1500,
                    UpscaledWidth = 2000,
                    UpscaledHeight = 3000,
                    ScaleFactor = SharedScaleFactor.TwoX,
                    MaxDimension = 4000,
                    MaxDimensionSelected = true,
                    MaxDimensionApplied = false,
                    SmartDownscaleFactor = null,
                    IsGrayscale = false,
                    // The encoding snapshot travels with the engine's record. Avif is the key
                    // case: its defined value 0 must reach the wire with its presence bit set,
                    // never be dropped as "unknown".
                    CompressionFormat = SharedCompressionFormat.Avif,
                    Quality = 85,
                };
                string source = CreateSourceCbz(directory);
                string destination = Path.Combine(directory, "out.cbz");
                var server = new FakePageServer(source, destination);
                var client = server.CreateClient();

                var engine = Substitute.For<IOnnxUpscaleEngine>();
                engine
                    .UpscaleFileStagedWithMetadataAsync(
                        Arg.Any<string>(),
                        Arg.Any<string>(),
                        Arg.Any<int>(),
                        Arg.Any<SharedCompressionFormat>(),
                        Arg.Any<int?>(),
                        Arg.Any<CancellationToken>(),
                        Arg.Any<double?>(),
                        Arg.Any<PreprocessedPageMetadata?>()
                    )
                    .Returns(ci =>
                        Task.FromResult(
                            new StagedUpscaleResult(
                                ReverseIntoAsync(ci.ArgAt<string>(0), ci.ArgAt<string>(1)),
                                engineMetadata
                            )
                        )
                    );
                var worker = new MangaJaNaiWorkerClient(
                    engine,
                    Substitute.For<IOnnxSessionFactory>(),
                    NullLogger<MangaJaNaiWorkerClient>.Instance
                );
                var sut = CreateClient(worker);

                await sut.RunAsync(client, 1, Profile, TestContext.Current.CancellationToken);

                Assert.Equal(2, server.UploadMetadataByPage.Count);
                foreach (
                    (
                        int pageIndex,
                        ProtoPageUpscaleMetadata metadata
                    ) in server.UploadMetadataByPage
                )
                {
                    Assert.Equal(pageIndex, metadata.PageIndex);
                    Assert.Equal((int)UpscaleModel.MangaJaNai2x1200pV1Esrgan70k, metadata.Model);
                    Assert.Equal("MangaJaNai2x1200pV1Esrgan70k.onnx", metadata.ModelFileName);
                    Assert.Equal("9.9.9-test", metadata.UpscalerVersion);
                    Assert.Equal(PageUpscaleExecutionSide.Worker, metadata.ExecutionSide);
                    Assert.True(metadata.HasUpscaledAtUnixMs);
                    Assert.True(metadata.UpscaledAtUnixMs > 0);
                    Assert.Equal(1000, metadata.OriginalWidth);
                    Assert.Equal(1500, metadata.OriginalHeight);
                    Assert.Equal(1000, metadata.PreprocessedWidth);
                    Assert.Equal(1500, metadata.PreprocessedHeight);
                    Assert.Equal(2000, metadata.UpscaledWidth);
                    Assert.Equal(3000, metadata.UpscaledHeight);
                    Assert.Equal(ScaleFactor.TwoX, metadata.ScaleFactor);
                    Assert.Equal(4000, metadata.MaxDimension);
                    Assert.True(metadata.HasMaxDimensionSelected);
                    Assert.True(metadata.MaxDimensionSelected);
                    Assert.True(metadata.HasMaxDimensionApplied);
                    Assert.False(metadata.MaxDimensionApplied);
                    Assert.False(metadata.HasSmartDownscaleFactor);
                    Assert.True(metadata.HasIsGrayscale);
                    Assert.False(metadata.IsGrayscale);
                    // The encoding snapshot from the engine's record rides through, Avif's 0 with
                    // its presence bit set.
                    Assert.True(metadata.HasCompressionFormat);
                    Assert.Equal((int)SharedCompressionFormat.Avif, metadata.CompressionFormat);
                    Assert.True(metadata.HasQuality);
                    Assert.Equal(85, metadata.Quality);
                    // The manifest names the page on both sides of the stream; the engine's record
                    // cannot know the archive context, so the client stamps them here.
                    Assert.Equal(pageIndex == 0 ? "001.jpg" : "002.jpg", metadata.SourceEntryName);
                    Assert.Equal(
                        pageIndex == 0 ? "001.webp" : "002.webp",
                        metadata.OutputEntryName
                    );
                }
            }
            finally
            {
                ServerCapabilities.Reset();
            }
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task RunAsync_WithSessionMetrics_WhenBudgetAlreadyExhausted_FailsTerminallyBeforeFetching()
    {
        string directory = Directory
            .CreateTempSubdirectory("page_stream_metrics_exhausted")
            .FullName;
        try
        {
            ServerCapabilities.Reset();
            try
            {
                ServerCapabilities.Negotiate((int)UpscalingCapabilities.SessionMetrics);
                string source = CreateSourceCbz(directory);
                string destination = Path.Combine(directory, "out.cbz");
                var server = new FakePageServer(source, destination)
                {
                    SpoolCommittedBytes = 10,
                    SpoolMaxTaskBytes = 10,
                };
                var client = server.CreateClient();
                var worker = new FakeWorkerClient();
                var sut = CreateClient(worker);

                InvalidOperationException error =
                    await Assert.ThrowsAsync<InvalidOperationException>(() =>
                        sut.RunAsync(client, 1, Profile, TestContext.Current.CancellationToken)
                    );

                Assert.Contains("per-task budget", error.Message);
                Assert.Equal(
                    PageStreamDisposition.Terminal,
                    RemoteTaskProcessor.ClassifyStreamingDisposition(error)
                );
                Assert.Empty(server.RequestedPages);
                Assert.Equal(0, worker.ProcessedPages);
                Assert.Empty(server.Uploaded);
            }
            finally
            {
                ServerCapabilities.Reset();
            }
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task RunAsync_WithSessionMetrics_StopsBeforeUploadingAPageThatWouldExceedTheBudget()
    {
        string directory = Directory.CreateTempSubdirectory("page_stream_metrics_page").FullName;
        try
        {
            ServerCapabilities.Reset();
            try
            {
                ServerCapabilities.Negotiate((int)UpscalingCapabilities.SessionMetrics);
                string source = CreateSourceCbz(directory);
                string destination = Path.Combine(directory, "out.cbz");
                // Each fake "upscaled" page is 3 bytes; a 4-byte budget accepts page 0 and must stop
                // page 1 before its bytes are sent.
                var server = new FakePageServer(source, destination)
                {
                    SpoolCommittedBytes = 0,
                    SpoolMaxTaskBytes = 4,
                };
                var client = server.CreateClient();
                // The test pins page 0 being accepted before page 1 is rejected, so uploads must be
                // serialized: with the default concurrent upload workers whichever page reserves the
                // 4-byte budget first is accepted, the other throws the terminal budget error and
                // cancels the in-flight sibling, and page 0 may never reach the server.
                var sut = CreateClient(
                    new FakeWorkerClient(),
                    scopeFactory: CreateScopeFactory(
                        workerConfig: new MangaIngestWithUpscaling.RemoteWorker.Configuration.WorkerConfig
                        {
                            ConcurrentUploads = 1,
                        }
                    )
                );

                InvalidOperationException error =
                    await Assert.ThrowsAsync<InvalidOperationException>(() =>
                        sut.RunAsync(client, 1, Profile, TestContext.Current.CancellationToken)
                    );

                Assert.Contains("per-task budget", error.Message);
                Assert.Equal(
                    PageStreamDisposition.Terminal,
                    RemoteTaskProcessor.ClassifyStreamingDisposition(error)
                );
                Assert.Equal(new[] { 0 }, server.Uploaded.Keys.Order());
                Assert.Contains(0, server.Completed);
                Assert.DoesNotContain(1, server.Completed);
                Assert.False(File.Exists(destination));
            }
            finally
            {
                ServerCapabilities.Reset();
            }
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task RunAsync_WithSessionMetrics_InFlightReservationIsChargedForAConcurrentPage()
    {
        // A page already admitted by one upload worker must be charged against the spool budget
        // while its upload is still in flight, so a second 3-byte page under the 4-byte budget is
        // rejected terminally before sending bytes. The controlled worker yields page 1 only once
        // page 0's upload has recorded its reservation and parked in CompleteAsync past its
        // cancellation-sensitive writes, making the two workers' view deterministic.
        string directory = Directory
            .CreateTempSubdirectory("page_stream_metrics_concurrent")
            .FullName;
        try
        {
            ServerCapabilities.Reset();
            try
            {
                ServerCapabilities.Negotiate((int)UpscalingCapabilities.SessionMetrics);
                string source = CreateSourceCbz(directory);
                string destination = Path.Combine(directory, "out.cbz");
                var server = new FakePageServer(source, destination)
                {
                    SpoolCommittedBytes = 0,
                    SpoolMaxTaskBytes = 4,
                    BlockUploads = true,
                };
                var client = server.CreateClient();
                var worker = Substitute.For<IMangaJaNaiWorkerClient>();
                worker
                    .RunChapterAsync(
                        Arg.Any<ChapterJobRequest>(),
                        Arg.Any<IAsyncEnumerable<ChapterPage>>(),
                        Arg.Any<IProgress<UpscaleProgress>?>(),
                        Arg.Any<Action<UpscaleJobFile>>(),
                        Arg.Any<CancellationToken>(),
                        Arg.Any<TimeSpan?>()
                    )
                    .Returns(async ci =>
                    {
                        ChapterJobRequest request = ci.ArgAt<ChapterJobRequest>(0);
                        IAsyncEnumerable<ChapterPage> pages = ci.ArgAt<
                            IAsyncEnumerable<ChapterPage>
                        >(1);
                        Action<UpscaleJobFile> onPageDone = ci.ArgAt<Action<UpscaleJobFile>>(3);
                        CancellationToken cancellationToken = ci.ArgAt<CancellationToken>(4);
                        await foreach (
                            ChapterPage page in pages.WithCancellation(cancellationToken)
                        )
                        {
                            byte[] sourceBytes = await File.ReadAllBytesAsync(
                                page.Path,
                                cancellationToken
                            );
                            string outputPath = Path.Combine(
                                request.OutputFolder,
                                $"{Path.GetFileNameWithoutExtension(page.Name)}.webp"
                            );
                            await File.WriteAllBytesAsync(
                                outputPath,
                                sourceBytes,
                                cancellationToken
                            );
                            onPageDone(
                                new UpscaleJobFile(page.Name, outputPath, UpscaleJobStatus.Success)
                            );

                            if (page.Index == 0)
                            {
                                // Page 1 is not queued until page 0's upload has reserved the
                                // budget and reached CompleteAsync, which ignores cancellation.
                                await server.FirstUploadStarted.Task.WaitAsync(
                                    TimeSpan.FromSeconds(30),
                                    cancellationToken
                                );
                                server.ReleaseUploads.TrySetResult();
                            }
                        }

                        return new UpscaleJobResult(
                            request.Id,
                            "ok",
                            new List<UpscaleJobFile>(),
                            0
                        );
                    });
                var sut = CreateClient(
                    worker,
                    scopeFactory: CreateScopeFactory(
                        workerConfig: new MangaIngestWithUpscaling.RemoteWorker.Configuration.WorkerConfig
                        {
                            ConcurrentUploads = 2,
                        }
                    )
                );

                Task run = sut.RunAsync(client, 1, Profile, TestContext.Current.CancellationToken);

                InvalidOperationException error =
                    await Assert.ThrowsAsync<InvalidOperationException>(() =>
                        run.WaitAsync(
                            TimeSpan.FromSeconds(30),
                            TestContext.Current.CancellationToken
                        )
                    );

                Assert.Contains("per-task budget", error.Message);
                Assert.Equal(
                    PageStreamDisposition.Terminal,
                    RemoteTaskProcessor.ClassifyStreamingDisposition(error)
                );
                int accepted = Assert.Single(server.Uploaded.Keys);
                Assert.Equal(3, server.Uploaded[accepted].Length);
                Assert.Contains(accepted, server.Completed);
                Assert.DoesNotContain(1 - accepted, server.Completed);
                Assert.Contains($"Uploading page {1 - accepted}", error.Message);
            }
            finally
            {
                ServerCapabilities.Reset();
            }
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task RunAsync_WithSessionMetrics_ResumedCommittedBytesCountTowardsBudget()
    {
        string directory = Directory.CreateTempSubdirectory("page_stream_metrics_resume").FullName;
        try
        {
            ServerCapabilities.Reset();
            try
            {
                ServerCapabilities.Negotiate((int)UpscalingCapabilities.SessionMetrics);
                string source = CreateSourceCbz(directory);
                string destination = Path.Combine(directory, "out.cbz");
                // Page 0 was adopted by this manifest for 3 bytes; adding the 3-byte page 1 to a
                // 5-byte budget would exceed it, so the worker must fail before uploading page 1.
                var server = new FakePageServer(source, destination)
                {
                    SpoolCommittedBytes = 3,
                    SpoolMaxTaskBytes = 5,
                };
                server.Completed.Add(0);
                var client = server.CreateClient();
                var sut = CreateClient(new FakeWorkerClient());

                InvalidOperationException error =
                    await Assert.ThrowsAsync<InvalidOperationException>(() =>
                        sut.RunAsync(client, 1, Profile, TestContext.Current.CancellationToken)
                    );

                Assert.Contains("5-byte per-task budget", error.Message);
                Assert.Equal(new[] { 1 }, server.RequestedPages);
                Assert.Empty(server.Uploaded);
            }
            finally
            {
                ServerCapabilities.Reset();
            }
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task RunAsync_WithSessionMetrics_ExactBudgetRemainingIsAllowed()
    {
        string directory = Directory.CreateTempSubdirectory("page_stream_metrics_exact").FullName;
        try
        {
            ServerCapabilities.Reset();
            try
            {
                ServerCapabilities.Negotiate((int)UpscalingCapabilities.SessionMetrics);
                string source = CreateSourceCbz(directory);
                string destination = Path.Combine(directory, "out.cbz");
                // 2 committed + the 3-byte remaining page is exactly the 5-byte budget, which the
                // server accepts (strict-greater check), so the worker must upload it.
                var server = new FakePageServer(source, destination)
                {
                    SpoolCommittedBytes = 2,
                    SpoolMaxTaskBytes = 5,
                };
                server.Completed.Add(0);
                var client = server.CreateClient();
                var sut = CreateClient(new FakeWorkerClient());

                await sut.RunAsync(client, 1, Profile, TestContext.Current.CancellationToken);

                Assert.Equal(new[] { 1 }, server.RequestedPages);
                Assert.Equal(new[] { 1 }, server.Uploaded.Keys.Order());
                Assert.True(File.Exists(destination));
            }
            finally
            {
                ServerCapabilities.Reset();
            }
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task RunAsync_WithoutSessionMetricsCapability_IgnoresManifestMetrics()
    {
        string directory = Directory.CreateTempSubdirectory("page_stream_metrics_legacy").FullName;
        try
        {
            // A server that did not negotiate SessionMetrics may still populate the fields (a future
            // partial rollout); a legacy worker must ignore them rather than changing its behaviour.
            ServerCapabilities.Reset();
            string source = CreateSourceCbz(directory);
            string destination = Path.Combine(directory, "out.cbz");
            var server = new FakePageServer(source, destination)
            {
                SpoolCommittedBytes = 10,
                SpoolMaxTaskBytes = 10,
            };
            var client = server.CreateClient();
            var sut = CreateClient(new FakeWorkerClient());

            await sut.RunAsync(client, 1, Profile, TestContext.Current.CancellationToken);

            Assert.Equal(new[] { 0, 1 }, server.RequestedPages);
            Assert.Equal(new[] { 0, 1 }, server.Uploaded.Keys.Order());
            Assert.True(File.Exists(destination));
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData(0L, null)]
    [InlineData(0L, 0L)]
    [Trait("Category", "Unit")]
    public async Task RunAsync_WithSessionMetricsNegotiatedButFieldsAbsentOrInvalid_KeepsLegacyBehaviour(
        long? committedBytes,
        long? maxTaskBytes
    )
    {
        string directory = Directory.CreateTempSubdirectory("page_stream_metrics_absent").FullName;
        try
        {
            ServerCapabilities.Reset();
            try
            {
                ServerCapabilities.Negotiate((int)UpscalingCapabilities.SessionMetrics);
                string source = CreateSourceCbz(directory);
                string destination = Path.Combine(directory, "out.cbz");
                var server = new FakePageServer(source, destination)
                {
                    SpoolCommittedBytes = committedBytes,
                    SpoolMaxTaskBytes = maxTaskBytes,
                };
                var client = server.CreateClient();
                var sut = CreateClient(new FakeWorkerClient());

                await sut.RunAsync(client, 1, Profile, TestContext.Current.CancellationToken);

                Assert.Equal(new[] { 0, 1 }, server.RequestedPages);
                Assert.Equal(new[] { 0, 1 }, server.Uploaded.Keys.Order());
                Assert.True(File.Exists(destination));
            }
            finally
            {
                ServerCapabilities.Reset();
            }
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RunAsync_WithPreprocessingMetadata_GroupsColourAndGrayscalePages()
    {
        string directory = Directory
            .CreateTempSubdirectory("page_stream_preprocess_group")
            .FullName;
        try
        {
            // Pages 0/2 are colour, 1/3 are grayscale, all the same shape. Preprocessing decodes
            // each page anyway, so its metadata tells the planner which pages are grayscale and
            // colour; it must group them as [0,2,1,3] instead of leaving the colour pages as
            // low-confidence singletons. Default conversion (PNG -> JPG) and smart downscale are
            // enabled; the final converted path must be the one handed to the engine.
            string source = CreateColourAndGrayscalePagesCbz(
                directory,
                isGrayscale: [false, true, false, true]
            );
            string destination = Path.Combine(directory, "out.cbz");
            var server = new FakePageServer(source, destination);
            var client = server.CreateClient();
            var worker = new FakeWorkerClient();
            var resize = new ImageResizeService(
                NullLogger<ImageResizeService>.Instance,
                Substitute.For<IStringLocalizer<ImageResizeService>>()
            );
            var sut = CreateClient(
                worker,
                CreateScopeFactory(resize),
                new UpscalerConfig { PageLookahead = 4 }
            );

            await sut.RunAsync(client, 1, Profile, TestContext.Current.CancellationToken);

            Assert.Equal(new[] { 0, 2, 1, 3 }, worker.SeenPages.Select(p => p.Index));
            Assert.All(worker.SeenPages, page => Assert.EndsWith(".jpg", page.Path));
            Assert.Equal(4, server.Uploaded.Count);
            Assert.True(File.Exists(destination));
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task RunAsync_WithoutPreprocessing_HeaderFallbackKeepsColourPagesAsSingletons()
    {
        string directory = Directory.CreateTempSubdirectory("page_stream_header_fallback").FullName;
        try
        {
            // With preprocessing disabled there is no metadata; the header-only fallback only
            // trusts a definitive grayscale header (the single-band pages). The colour headers are
            // unknown/low-confidence singletons, so the planner stays at [0,1,3,2], not [0,2,1,3].
            string source = CreateColourAndGrayscalePagesCbz(
                directory,
                isGrayscale: [false, true, false, true]
            );
            string destination = Path.Combine(directory, "out.cbz");
            var server = new FakePageServer(source, destination);
            var client = server.CreateClient();
            var worker = new FakeWorkerClient();
            var resize = Substitute.For<IImageResizeService>();
            var sut = CreateClient(
                worker,
                CreateScopeFactory(resize),
                new UpscalerConfig
                {
                    ImageFormatConversionRules = [],
                    EnableSmartDownscale = false,
                    PageLookahead = 4,
                }
            );

            await sut.RunAsync(client, 1, Profile, TestContext.Current.CancellationToken);

            Assert.Equal(new[] { 0, 1, 3, 2 }, worker.SeenPages.Select(p => p.Index));
            Assert.All(worker.SeenPages, page => Assert.EndsWith(".png", page.Path));
            await resize
                .DidNotReceiveWithAnyArgs()
                .PreprocessImageInPlaceWithMetadataAsync(
                    default!,
                    default!,
                    TestContext.Current.CancellationToken
                );
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Theory]
    [InlineData(false, 4)]
    [InlineData(true, 1)]
    [Trait("Category", "Unit")]
    public async Task RunAsync_WithGroupingDisabledOrLookaheadOne_KeepsSingleSequentialStream(
        bool pageGrouping,
        int pageLookahead
    )
    {
        string directory = Directory.CreateTempSubdirectory("page_stream_no_grouping").FullName;
        try
        {
            // The same shape mix the grouping test reorders: if grouping or windowing applied, the
            // order would be [0,2,3,1]. Both the grouping-off flag and a lookahead of 1 must keep
            // the legacy single GetPages stream in manifest order.
            string source = CreateGrayscalePagesCbz(
                directory,
                (100, 100),
                (200, 200),
                (100, 100),
                (100, 100)
            );
            string destination = Path.Combine(directory, "out.cbz");
            var server = new FakePageServer(source, destination);
            var client = server.CreateClient();
            var worker = new FakeWorkerClient();
            var sut = CreateClient(
                worker,
                config: new UpscalerConfig
                {
                    ImageFormatConversionRules = [],
                    PageGrouping = pageGrouping,
                    PageLookahead = pageLookahead,
                }
            );

            await sut.RunAsync(client, 1, Profile, TestContext.Current.CancellationToken);

            Assert.Single(server.PageRequests);
            Assert.Equal(new[] { 0, 1, 2, 3 }, server.PageRequests[0]);
            Assert.Equal(new[] { 0, 1, 2, 3 }, worker.SeenPages.Select(p => p.Index));
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task RunAsync_WithUnknownPageMetadata_KeepsOriginalOrder()
    {
        string directory = Directory.CreateTempSubdirectory("page_stream_low_confidence").FullName;
        try
        {
            // The fetched bytes are not decodable images, so the header read fails and every page is
            // low confidence: the planner must keep the manifest order rather than grouping them.
            string source = CreateManyPageSourceCbz(directory, pageCount: 4);
            string destination = Path.Combine(directory, "out.cbz");
            var server = new FakePageServer(source, destination);
            var client = server.CreateClient();
            var worker = new FakeWorkerClient();
            var sut = CreateClient(
                worker,
                config: new UpscalerConfig { ImageFormatConversionRules = [], PageLookahead = 4 }
            );

            await sut.RunAsync(client, 1, Profile, TestContext.Current.CancellationToken);

            Assert.Single(server.PageRequests);
            Assert.Equal(new[] { 0, 1, 2, 3 }, server.PageRequests[0]);
            Assert.Equal(new[] { 0, 1, 2, 3 }, worker.SeenPages.Select(p => p.Index));
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task RunAsync_WithFormatConversionAcrossWindows_DeletesConvertedPagesWhenDone()
    {
        string directory = Directory
            .CreateTempSubdirectory("page_stream_conversion_windows")
            .FullName;
        try
        {
            string source = Path.Combine(directory, "source.cbz");
            using (ZipArchive zip = ZipFile.Open(source, ZipArchiveMode.Create))
            {
                for (int i = 1; i <= 5; i++)
                {
                    WriteEntry(zip, $"{i:D3}.png", new byte[] { 1, 2, 3 });
                }
            }

            string destination = Path.Combine(directory, "out.cbz");
            var server = new FakePageServer(source, destination);
            var client = server.CreateClient();

            var resize = Substitute.For<IImageResizeService>();
            resize
                .PreprocessImageInPlaceWithMetadataAsync(
                    Arg.Any<string>(),
                    Arg.Any<ImagePreprocessingOptions>(),
                    Arg.Any<CancellationToken>()
                )
                .Returns(ci =>
                {
                    string input = ci.ArgAt<string>(0);
                    string converted = Path.ChangeExtension(input, ".jpg");
                    File.WriteAllBytes(converted, [0xFF, 0xD8, 0xFF]);
                    File.Delete(input);
                    return Task.FromResult(new PreprocessedImageResult(converted, null));
                });

            var existenceAfterDone = new List<(string Path, bool Exists)>();
            var worker = new FakeWorkerClient
            {
                AfterPageDone = page => existenceAfterDone.Add((page.Path, File.Exists(page.Path))),
            };
            var sut = CreateClient(
                worker,
                CreateScopeFactory(resize),
                new UpscalerConfig { PageLookahead = 2 }
            );

            await sut.RunAsync(client, 1, Profile, TestContext.Current.CancellationToken);

            Assert.Equal(3, server.PageRequests.Count);
            Assert.Equal(new[] { 0, 1 }, server.PageRequests[0]);
            Assert.Equal(new[] { 2, 3 }, server.PageRequests[1]);
            Assert.Equal(new[] { 4 }, server.PageRequests[2]);
            Assert.Equal(5, existenceAfterDone.Count);
            Assert.All(existenceAfterDone, entry =>
            {
                Assert.EndsWith(".jpg", entry.Path);
                Assert.False(
                    entry.Exists,
                    "The converted page must be deleted once its page is reported done, across every window."
                );
            });
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task RunAsync_WhenAPageFailsInAnEarlyWindow_StopsFurtherWindowsAndCleansWorkDirectory()
    {
        string directory = Directory.CreateTempSubdirectory("page_stream_window_fail").FullName;
        try
        {
            string source = CreateManyPageSourceCbz(directory, pageCount: 6);
            string destination = Path.Combine(directory, "out.cbz");
            var server = new FakePageServer(source, destination);
            var client = server.CreateClient();
            var worker = new FakeWorkerClient
            {
                DropAfterPages = 1,
                DropException = new IOException("simulated crash"),
            };
            var sut = CreateClient(
                worker,
                config: new UpscalerConfig { ImageFormatConversionRules = [], PageLookahead = 2 }
            );

            await Assert.ThrowsAsync<IOException>(() =>
                sut.RunAsync(client, 1, Profile, TestContext.Current.CancellationToken)
            );

            // With overlapped window prefetching, window [2, 3] may already be in flight while
            // window [0, 1] is processed, but later windows (e.g. [4, 5]) are never scheduled.
            Assert.InRange(server.PageRequests.Count, 1, 2);
            Assert.Equal(new[] { 0, 1 }, server.PageRequests[0]);
            Assert.DoesNotContain(server.PageRequests, req => req.Contains(4));

            ChapterPage first = Assert.Single(worker.SeenPages);
            string sourceDirectory = Path.GetDirectoryName(first.Path)!;
            Assert.False(
                Directory.Exists(Path.GetDirectoryName(sourceDirectory)),
                "The fetched-but-unprocessed page of the aborted window must be cleaned up with the work directory."
            );
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task RunAsync_WhenCancelledInAnEarlyWindow_StopsFurtherWindowsAndCleansWorkDirectory()
    {
        string directory = Directory.CreateTempSubdirectory("page_stream_window_cancel").FullName;
        try
        {
            string source = CreateManyPageSourceCbz(directory, pageCount: 6);
            string destination = Path.Combine(directory, "out.cbz");
            var server = new FakePageServer(source, destination);
            var client = server.CreateClient();
            using var cts = new CancellationTokenSource();
            var worker = new FakeWorkerClient { AfterPageDone = _ => cts.Cancel() };
            var sut = CreateClient(
                worker,
                config: new UpscalerConfig { ImageFormatConversionRules = [], PageLookahead = 2 }
            );

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                sut.RunAsync(client, 1, Profile, cts.Token)
            );

            Assert.True(worker.Canceled);
            Assert.InRange(server.PageRequests.Count, 1, 2);
            Assert.Equal(new[] { 0, 1 }, server.PageRequests[0]);
            Assert.DoesNotContain(server.PageRequests, req => req.Contains(4));

            ChapterPage first = worker.SeenPages[0];
            string sourceDirectory = Path.GetDirectoryName(first.Path)!;
            Assert.False(
                Directory.Exists(Path.GetDirectoryName(sourceDirectory)),
                "The fetched-but-unprocessed page of the cancelled window must be cleaned up with the work directory."
            );
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Theory]
    [InlineData("attempt-42")]
    [InlineData("")]
    [Trait("Category", "Unit")]
    public async Task RunAsync_EchoesTheManifestAttemptIdOnEveryUploadChunk(string attemptId)
    {
        string directory = Directory.CreateTempSubdirectory("page_stream_attempt").FullName;
        try
        {
            string source = CreateManyPageSourceCbz(directory, pageCount: 5);
            string destination = Path.Combine(directory, "out.cbz");
            var server = new FakePageServer(source, destination) { AttemptId = attemptId };
            var client = server.CreateClient();
            var sut = CreateClient(
                new FakeWorkerClient(),
                config: new UpscalerConfig { ImageFormatConversionRules = [], PageLookahead = 2 }
            );

            await sut.RunAsync(client, 1, Profile, TestContext.Current.CancellationToken);

            Assert.Equal(5, server.Uploaded.Count);
            Assert.NotEmpty(server.UploadChunkAttemptIds);
            // Every chunk of every upload (data and terminating) echoes the manifest's attempt id;
            // an empty id is the legacy shape an old server sends.
            Assert.All(server.UploadChunkAttemptIds, value => Assert.Equal(attemptId, value));
            Assert.True(
                server.UploadChunkAttemptIds.Count > server.Uploaded.Count,
                "Expected both data and terminating chunks to be checked."
            );
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Theory]
    [InlineData("detect-attempt-7")]
    [InlineData("")]
    [Trait("Category", "Unit")]
    public async Task RunDetectionAsync_EchoesTheManifestAttemptIdOnEveryDetectionUpload(
        string attemptId
    )
    {
        string directory = Directory.CreateTempSubdirectory("page_detect_attempt").FullName;
        try
        {
            string source = CreateManyPageSourceCbz(directory, pageCount: 2);
            string destination = Path.Combine(directory, "out.cbz");
            var server = new FakePageServer(source, destination)
            {
                ManifestTaskType = TaskType.SplitDetection,
                AttemptId = attemptId,
            };
            var client = server.CreateClient();
            var detection = Substitute.For<ISplitDetectionService>();
            detection
                .DetectSplitsAsync(
                    Arg.Any<string>(),
                    Arg.Any<IProgress<UpscaleProgress>?>(),
                    Arg.Any<CancellationToken>()
                )
                .Returns(ci => new List<SplitDetectionResult>
                {
                    new() { ImagePath = ci.Arg<string>(), Count = 0 },
                });
            var sut = CreateClient(new FakeWorkerClient(), CreateDetectionScopeFactory(detection));

            await sut.RunDetectionAsync(client, 1, TestContext.Current.CancellationToken);

            Assert.Equal(2, server.DetectionAttemptIds.Count);
            Assert.All(server.DetectionAttemptIds, value => Assert.Equal(attemptId, value));
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task RunAsync_WhenTheServerRejectsAStaleAttempt_RestartsTheChapter()
    {
        string directory = Directory.CreateTempSubdirectory("page_stream_stale_attempt").FullName;
        try
        {
            string source = CreateManyPageSourceCbz(directory, pageCount: 3);
            string destination = Path.Combine(directory, "out.cbz");
            var server = new FakePageServer(source, destination)
            {
                AttemptId = "attempt-new",
                ExpectedUploadAttemptId = "attempt-old",
            };
            var client = server.CreateClient();
            var sut = CreateClient(new FakeWorkerClient());

            var error = await Assert.ThrowsAsync<PageStreamRestartException>(() =>
                sut.RunAsync(client, 1, Profile, TestContext.Current.CancellationToken)
            );

            Assert.Contains("stale attempt", error.Message);
            Assert.Empty(server.Uploaded);
            Assert.Equal(
                PageStreamDisposition.Retry,
                RemoteTaskProcessor.ClassifyStreamingDisposition(error)
            );
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task RunDetectionAsync_WhenTheServerRejectsAStaleAttempt_RestartsTheChapter()
    {
        string directory = Directory.CreateTempSubdirectory("page_detect_stale_attempt").FullName;
        try
        {
            string source = CreateManyPageSourceCbz(directory, pageCount: 2);
            string destination = Path.Combine(directory, "out.cbz");
            var server = new FakePageServer(source, destination)
            {
                ManifestTaskType = TaskType.SplitDetection,
                AttemptId = "attempt-new",
                ExpectedDetectionAttemptId = "attempt-old",
            };
            var client = server.CreateClient();
            var detection = Substitute.For<ISplitDetectionService>();
            detection
                .DetectSplitsAsync(
                    Arg.Any<string>(),
                    Arg.Any<IProgress<UpscaleProgress>?>(),
                    Arg.Any<CancellationToken>()
                )
                .Returns(ci => new List<SplitDetectionResult>
                {
                    new() { ImagePath = ci.Arg<string>(), Count = 0 },
                });
            var sut = CreateClient(new FakeWorkerClient(), CreateDetectionScopeFactory(detection));

            var error = await Assert.ThrowsAsync<PageStreamRestartException>(() =>
                sut.RunDetectionAsync(client, 1, TestContext.Current.CancellationToken)
            );

            Assert.Contains("stale attempt", error.Message);
            Assert.Equal(
                PageStreamDisposition.Retry,
                RemoteTaskProcessor.ClassifyStreamingDisposition(error)
            );
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    private static PageStreamClient CreateClient(
        IMangaJaNaiWorkerClient worker,
        IServiceScopeFactory? scopeFactory = null,
        UpscalerConfig? config = null,
        IEngineIdentityProvider? engineIdentity = null
    ) =>
        new(
            worker,
            scopeFactory ?? CreateScopeFactory(),
            Options.Create(config ?? new UpscalerConfig { ImageFormatConversionRules = [] }),
            engineIdentity ?? new StubEngineIdentityProvider(),
            Substitute.For<ILogger<PageStreamClient>>()
        );

    private static IServiceScopeFactory CreateScopeFactory(
        IImageResizeService? resize = null,
        MangaIngestWithUpscaling.RemoteWorker.Configuration.WorkerConfig? workerConfig = null
    )
    {
        resize ??= Substitute.For<IImageResizeService>();
        var provider = Substitute.For<IServiceProvider>();
        provider.GetService(typeof(IImageResizeService)).Returns(resize);
        if (workerConfig is not null)
        {
            provider
                .GetService(
                    typeof(Microsoft.Extensions.Options.IOptions<MangaIngestWithUpscaling.RemoteWorker.Configuration.WorkerConfig>)
                )
                .Returns(Options.Create(workerConfig));
        }
        var scope = Substitute.For<IServiceScope>();
        scope.ServiceProvider.Returns(provider);
        var factory = Substitute.For<IServiceScopeFactory>();
        factory.CreateScope().Returns(scope);
        return factory;
    }

    private static IServiceScopeFactory CreateDetectionScopeFactory(
        ISplitDetectionService detection
    )
    {
        var provider = Substitute.For<IServiceProvider>();
        provider.GetService(typeof(ISplitDetectionService)).Returns(detection);
        var scope = Substitute.For<IServiceScope>();
        scope.ServiceProvider.Returns(provider);
        var factory = Substitute.For<IServiceScopeFactory>();
        factory.CreateScope().Returns(scope);
        return factory;
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task RunAsync_WithMoreFailedPagesThanTheUploadBacklog_DoesNotWedge()
    {
        // The page-done callback acquires a bounded upload slot (UploadBacklogLimit = 8) and the
        // upload loop is what releases it. A failed page that hands nothing to the loop and releases
        // nothing burns its slot for good, so the ninth failure would block the callback — and the
        // wait token is linked only to shutdown, so the worker would never process another task. More
        // pages than the backlog is what makes that visible: this must fail the chapter, not hang.
        string directory = Directory.CreateTempSubdirectory("page_stream_slots").FullName;
        try
        {
            string source = CreateManyPageSourceCbz(directory, 12);
            string destination = Path.Combine(directory, "out.cbz");
            var server = new FakePageServer(source, destination);
            var client = server.CreateClient();
            var sut = CreateClient(new FakeWorkerClient { PageStatus = UpscaleJobStatus.Error });

            Task run = sut.RunAsync(client, 1, Profile, CancellationToken.None);

            // A wedge surfaces as this never completing, which the timeout turns into a failure.
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                run.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken)
            );
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    private static string CreateSourceCbz(string directory)
    {
        string path = Path.Combine(directory, "source.cbz");
        using ZipArchive zip = ZipFile.Open(path, ZipArchiveMode.Create);
        WriteEntry(zip, "001.jpg", new byte[] { 1, 2, 3 });
        WriteEntry(zip, "002.jpg", new byte[] { 4, 5, 6 });
        WriteEntry(zip, "ComicInfo.xml", "<ComicInfo/>"u8.ToArray());
        return path;
    }

    private static string CreateManyPageSourceCbz(string directory, int pageCount)
    {
        string path = Path.Combine(directory, "source.cbz");
        using ZipArchive zip = ZipFile.Open(path, ZipArchiveMode.Create);
        for (int i = 1; i <= pageCount; i++)
        {
            WriteEntry(zip, $"{i:D3}.jpg", new byte[] { 1, 2, 3 });
        }

        return path;
    }

    private static string CreateGrayscalePagesCbz(
        string directory,
        params (int Width, int Height)[] pages
    )
    {
        string path = Path.Combine(directory, "source.cbz");
        using ZipArchive zip = ZipFile.Open(path, ZipArchiveMode.Create);
        for (int i = 0; i < pages.Length; i++)
        {
            (int width, int height) = pages[i];
            byte[] pixels = new byte[width * height];
            Array.Fill(pixels, (byte)128);
            // A one-band PNG reads back with one band / Bw interpretation, which is the cheap
            // definitive grayscale signal the worker's header-only metadata read relies on.
            using NetVips.Image image = NetVips.Image.NewFromMemory(
                pixels,
                width,
                height,
                1,
                NetVips.Enums.BandFormat.Uchar
            );
            WriteEntry(zip, $"{i + 1:D3}.png", image.PngsaveBuffer());
        }

        return path;
    }

    private static string CreateColourAndGrayscalePagesCbz(
        string directory,
        params bool[] isGrayscale
    )
    {
        const int width = 64;
        const int height = 96;
        string path = Path.Combine(directory, "source.cbz");
        using ZipArchive zip = ZipFile.Open(path, ZipArchiveMode.Create);
        for (int i = 0; i < isGrayscale.Length; i++)
        {
            bool gray = isGrayscale[i];
            int bands = gray ? 1 : 3;
            byte[] pixels = new byte[width * height * bands];
            for (int y = 0; y < height; y++)
            {
                for (int x = 0; x < width; x++)
                {
                    bool light = (x + y) % 2 == 0;
                    int offset = (y * width + x) * bands;
                    if (gray)
                    {
                        pixels[offset] = light ? (byte)240 : (byte)10;
                    }
                    else if (light)
                    {
                        // A saturated red tile and a blue tile keep the colour PNG three-band and
                        // not grayscale by pixel equality.
                        pixels[offset] = 240;
                        pixels[offset + 1] = 20;
                        pixels[offset + 2] = 20;
                    }
                    else
                    {
                        pixels[offset] = 20;
                        pixels[offset + 1] = 20;
                        pixels[offset + 2] = 240;
                    }
                }
            }

            using NetVips.Image image = NetVips.Image.NewFromMemory(
                pixels,
                width,
                height,
                bands,
                NetVips.Enums.BandFormat.Uchar
            );
            WriteEntry(zip, $"{i + 1:D3}.png", image.PngsaveBuffer());
        }

        return path;
    }

    private static void WriteEntry(ZipArchive zip, string name, byte[] data)
    {
        ZipArchiveEntry entry = zip.CreateEntry(name);
        using Stream stream = entry.Open();
        stream.Write(data);
    }

    private static byte[] ReadEntry(ZipArchive zip, string name)
    {
        using Stream stream = zip.GetEntry(name)!.Open();
        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);
        return buffer.ToArray();
    }

    /// <summary>Stubbed gRPC server: manifest, page fetch, and per-page upload with assembly.</summary>
    private sealed class FakePageServer
    {
        private const string Identity = "identity";
        private readonly string _sourcePath;
        private readonly string _destinationPath;

        public FakePageServer(string sourcePath, string destinationPath)
        {
            _sourcePath = sourcePath;
            _destinationPath = destinationPath;
            using ZipArchive zip = ZipFile.OpenRead(sourcePath);
            int index = 0;
            foreach (ZipArchiveEntry entry in zip.Entries)
            {
                if (string.IsNullOrEmpty(entry.Name))
                {
                    continue;
                }

                if (!ImageConstants.IsSupportedImageExtension(Path.GetExtension(entry.FullName)))
                {
                    continue;
                }

                string stem = Path.GetFileNameWithoutExtension(entry.FullName);
                Pages.Add(
                    new PageDescriptor
                    {
                        Index = index,
                        SourceName = entry.FullName,
                        OutputName = $"{stem}.webp",
                    }
                );
                index++;
            }
        }

        public List<PageDescriptor> Pages { get; } = new();
        public HashSet<int> Completed { get; } = new();
        public List<int> RequestedPages { get; } = new();

        /// <summary>
        /// The page indexes of each <c>GetPages</c> request, in request order, so a test can assert
        /// the client's windowing instead of only the union of requested pages.
        /// </summary>
        public List<List<int>> PageRequests { get; } = new();

        /// <summary>The attempt id the manifest reports; empty is the legacy (pre-attempt) shape.</summary>
        public string AttemptId { get; set; } = "attempt-1";

        /// <summary>
        /// Capability-gated spool metrics to advertise in the manifest. Null leaves the proto
        /// optional field unset, modelling an older server or a partial manifest.
        /// </summary>
        public long? SpoolCommittedBytes { get; set; }
        public long? SpoolMaxTaskBytes { get; set; }

        /// <summary>
        /// Whether the manifest advertises a durable spool. Defaults to a new server; tests that
        /// model an old server set this false together with an empty <see cref="AttemptId" />.
        /// </summary>
        public bool DurableSpool { get; set; } = true;

        /// <summary>The attempt id carried by every <c>UploadPageChunk</c> the client sent, in order.</summary>
        public List<string> UploadChunkAttemptIds { get; } = new();

        /// <summary>
        /// The per-page execution metadata each upload's final chunk carried, keyed by page index.
        /// A page is absent when its final chunk carried none (a legacy negotiation or a worker
        /// with nothing to report).
        /// </summary>
        public Dictionary<int, ProtoPageUpscaleMetadata> UploadMetadataByPage { get; } = new();

        /// <summary>
        /// How many upload chunks across all uploads carried per-page metadata. The final chunk is
        /// the only legitimate carrier, so a chapter of N pages with metadata sent must report N.
        /// </summary>
        public int ChunksCarryingMetadata { get; private set; }

        /// <summary>The attempt id carried by every detection upload the client sent, in order.</summary>
        public List<string> DetectionAttemptIds { get; } = new();

        /// <summary>
        /// When set, an upload whose attempt id differs is rejected non-terminally as a stale
        /// attempt, reproducing a chapter that was reset or re-manifested after this manifest.
        /// </summary>
        public string? ExpectedUploadAttemptId { get; set; }

        /// <summary>Same stale-attempt rejection for detection uploads.</summary>
        public string? ExpectedDetectionAttemptId { get; set; }

        public HashSet<int> OmitFromFetch { get; } = new();
        public HashSet<int> FailUploadForPage { get; } = new();
        public HashSet<int> RestartUploadForPage { get; } = new();

        /// <summary>
        /// Manifest indexes streamed even though the client did not request them — a protocol slip
        /// this server never makes (GetPages echoes only the requested indexes), reproduced to pin
        /// the completeness guard against a count-based comparison.
        /// </summary>
        public HashSet<int> ExtraFetchIndexes { get; } = new();

        /// <summary>
        /// A page index the manifest never described, streamed before the requested pages — a protocol
        /// slip the real server cannot produce. Reproduces the client-side manifest lookup.
        /// </summary>
        public int? UnknownFetchIndex { get; set; }

        /// <summary>The engine identity the client sent on the manifest request.</summary>
        public string? ManifestEngineIdentity { get; private set; }

        /// <summary>The engine identity carried by each upload the client sent, in order.</summary>
        public List<string> UploadEngineIdentities { get; } = new();

        /// <summary>Completes with the first KeepAlive the client sends.</summary>
        public TaskCompletionSource<KeepAliveRequest> FirstKeepAlive { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>Invoked with the page index of each upload, before the response is produced.</summary>
        public Action<int>? OnUploadPage { get; set; }

        /// <summary>Largest page (pixels) the manifest reports, for the worker's timeout scaling.</summary>
        public long MaxPagePixels { get; set; }

        /// <summary>Pages whose fetch yields only the terminating chunk (a 0-byte source entry).</summary>
        public HashSet<int> EmptyFetchForPage { get; } = new();

        /// <summary>
        /// Pages whose terminating chunk is sent twice, after the file it closed — a protocol slip
        /// this server never makes (GetPages iterates distinct indexes), reproduced for the guard
        /// against it.
        /// </summary>
        public HashSet<int> DuplicateLastChunkForPage { get; } = new();

        /// <summary>
        /// Pages whose first data chunk is sent twice while the page is still open — the shape that
        /// would append the same bytes to a page that is not finished. Unlike the duplicate-after-
        /// completion case this cannot be skipped safely: the page would be assembled from a byte
        /// stream the server never sent, and the upscaler would commit it as a result.
        /// </summary>
        public HashSet<int> RepeatFirstChunkForPage { get; } = new();
        public Dictionary<int, byte[]> Uploaded { get; } = new();
        private readonly Lock _uploadLock = new();
        private bool _assembled;
        public bool OmitPagesWhenComplete { get; set; }
        public string PreprocessingJson { get; set; } = string.Empty;
        public TaskType ManifestTaskType { get; set; } = TaskType.Upscale;

        /// <summary>Hold every upload inside <c>CompleteAsync</c> until <see cref="ReleaseUploads" />.</summary>
        public bool BlockUploads { get; set; }
        public TaskCompletionSource FirstUploadStarted { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseUploads { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>
        /// When set, the upload for this page parks inside its first chunk write until the write's
        /// cancellation token is cancelled. The wait completes synchronously on the cancelling
        /// thread (no RunContinuationsAsynchronously), reproducing a cancellation-aware write whose
        /// fault runs inline inside the cancellation that triggered it.
        /// </summary>
        public int? HoldUploadWriteForPage { get; set; }
        public TaskCompletionSource UploadWriteHeld { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>
        /// Completes with the page index of the first successful detection upload the client sent,
        /// so a test can order work after it without polling the non-thread-safe Completed set.
        /// </summary>
        public TaskCompletionSource<int> FirstDetectionUpload { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>
        /// When set, the page stream holds open after the first page's terminating chunk until
        /// <see cref="ReleaseFetch" />, so a test can deterministically race an upload failure against
        /// an in-flight fetch (the stream is still open when the upload fails, and the cancellation
        /// therefore surfaces from the stream reader rather than at a page boundary).
        /// </summary>
        public bool HoldFetchAfterFirstPage { get; set; }

        /// <summary>Set once the stream is parked in the hold, so a test can order work against it.</summary>
        public TaskCompletionSource FetchHeld { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>Releases a stream held by <see cref="HoldFetchAfterFirstPage" />.</summary>
        public TaskCompletionSource ReleaseFetch { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public UpscalingService.UpscalingServiceClient CreateClient()
        {
            var client = Substitute.For<UpscalingService.UpscalingServiceClient>();
            client
                .GetPageManifestAsync(
                    Arg.Any<PageManifestRequest>(),
                    Arg.Any<Metadata>(),
                    Arg.Any<DateTime?>(),
                    Arg.Any<CancellationToken>()
                )
                .Returns(ci =>
                {
                    ManifestEngineIdentity = ci.Arg<PageManifestRequest>().EngineIdentity;
                    return Unary(BuildManifest());
                });
            client
                .GetPages(
                    Arg.Any<GetPagesRequest>(),
                    Arg.Any<Metadata>(),
                    Arg.Any<DateTime?>(),
                    Arg.Any<CancellationToken>()
                )
                .Returns(ci => ServerStream(GetChunks(ci.Arg<GetPagesRequest>())));
            client
                .UploadPage(Arg.Any<Metadata>(), Arg.Any<DateTime?>(), Arg.Any<CancellationToken>())
                .Returns(_ => ClientStream());
            client
                .UploadPageDetectionAsync(
                    Arg.Any<UploadPageDetectionRequest>(),
                    Arg.Any<Metadata>(),
                    Arg.Any<DateTime?>(),
                    Arg.Any<CancellationToken>()
                )
                .Returns(ci =>
                {
                    UploadPageDetectionRequest request = ci.Arg<UploadPageDetectionRequest>();
                    DetectionAttemptIds.Add(request.AttemptId);
                    if (
                        ExpectedDetectionAttemptId is string expected
                        && request.AttemptId != expected
                    )
                    {
                        return Unary(
                            new UploadDetectionResultResponse
                            {
                                Success = false,
                                Message = "stale attempt",
                                Terminal = false,
                            }
                        );
                    }

                    Completed.Add(request.PageIndex);
                    FirstDetectionUpload.TrySetResult(request.PageIndex);
                    return Unary(new UploadDetectionResultResponse { Success = true });
                });
            client
                .KeepAliveAsync(
                    Arg.Any<KeepAliveRequest>(),
                    Arg.Any<Metadata>(),
                    Arg.Any<DateTime?>(),
                    Arg.Any<CancellationToken>()
                )
                .Returns(ci =>
                {
                    KeepAliveRequest request = ci.Arg<KeepAliveRequest>();
                    FirstKeepAlive.TrySetResult(request);
                    return Unary(new KeepAliveResponse { IsAlive = true });
                });
            return client;
        }

        private PageManifestResponse BuildManifest()
        {
            var response = new PageManifestResponse
            {
                TaskId = 1,
                TaskIdentity = Identity,
                TaskType = ManifestTaskType,
                Complete = Completed.Count >= Pages.Count,
                PreprocessingJson = PreprocessingJson,
                MaxPagePixels = MaxPagePixels,
                AttemptId = AttemptId,
                DurableSpool = DurableSpool,
            };
            // The real server omits the descriptors when it reports the chapter as already
            // complete; allow tests to reproduce that shape.
            if (!(OmitPagesWhenComplete && response.Complete))
            {
                response.Pages.AddRange(Pages);
            }
            response.CompletedPages.AddRange(Completed);
            if (SpoolCommittedBytes is long committed)
            {
                response.SpoolCommittedBytes = committed;
            }

            if (SpoolMaxTaskBytes is long max)
            {
                response.SpoolMaxTaskBytes = max;
            }

            return response;
        }

        private IEnumerable<PageChunk> GetChunks(GetPagesRequest request)
        {
            PageRequests.Add(request.PageIndexes.ToList());
            using ZipArchive zip = ZipFile.OpenRead(_sourcePath);
            Dictionary<string, ZipArchiveEntry> entries = zip.Entries.ToDictionary(e => e.FullName);

            // An index the manifest never described, sent first so the client hits it before any page
            // completes. A real server cannot produce this (GetPages iterates the requested indexes).
            if (UnknownFetchIndex is int unknown)
            {
                PageDescriptor page = Pages[0];
                using Stream stream = entries[page.SourceName].Open();
                using var buffer = new MemoryStream();
                stream.CopyTo(buffer);
                byte[] bytes = buffer.ToArray();
                yield return new PageChunk
                {
                    TaskId = 1,
                    PageIndex = unknown,
                    ChunkNumber = 0,
                    Chunk = ByteString.CopyFrom(bytes),
                };
                yield return new PageChunk
                {
                    TaskId = 1,
                    PageIndex = unknown,
                    ChunkNumber = 1,
                    IsLast = true,
                };
            }

            foreach (int index in request.PageIndexes)
            {
                RequestedPages.Add(index);
                if (OmitFromFetch.Contains(index))
                {
                    continue;
                }

                foreach (PageChunk chunk in PageChunks(index, entries))
                {
                    yield return chunk;
                }
            }

            // A manifest page the client never asked for. A real server cannot produce this
            // (GetPages iterates the requested indexes), but it is the shape that defeats a
            // count-based completeness check, so the guard is tested against it.
            foreach (int index in ExtraFetchIndexes)
            {
                foreach (PageChunk chunk in PageChunks(index, entries))
                {
                    yield return chunk;
                }
            }
        }

        private IEnumerable<PageChunk> PageChunks(
            int index,
            Dictionary<string, ZipArchiveEntry> entries
        )
        {
            PageDescriptor page = Pages.First(p => p.Index == index);
            using Stream stream = entries[page.SourceName].Open();
            using var buffer = new MemoryStream();
            stream.CopyTo(buffer);
            byte[] bytes = buffer.ToArray();

            int chunkNumber = 0;
            if (!EmptyFetchForPage.Contains(index))
            {
                bool first = true;
                for (int offset = 0; offset < bytes.Length; offset += 4096)
                {
                    int length = Math.Min(4096, bytes.Length - offset);
                    var chunk = new PageChunk
                    {
                        TaskId = 1,
                        PageIndex = index,
                        ChunkNumber = chunkNumber++,
                        Chunk = ByteString.CopyFrom(bytes, offset, length),
                    };
                    yield return chunk;

                    if (first && RepeatFirstChunkForPage.Contains(index))
                    {
                        yield return chunk;
                    }

                    first = false;
                }
            }

            yield return new PageChunk
            {
                TaskId = 1,
                PageIndex = index,
                ChunkNumber = chunkNumber,
                IsLast = true,
            };

            if (DuplicateLastChunkForPage.Contains(index))
            {
                yield return new PageChunk
                {
                    TaskId = 1,
                    PageIndex = index,
                    ChunkNumber = chunkNumber,
                    IsLast = true,
                };
            }
        }

        private AsyncClientStreamingCall<UploadPageChunk, UploadPageResponse> ClientStream()
        {
            var response = new TaskCompletionSource<UploadPageResponse>(
                TaskCreationOptions.RunContinuationsAsynchronously
            );
            var writer = new FakeClientStreamWriter<UploadPageChunk>(
                async chunks =>
                {
                    if (chunks.Count == 0)
                    {
                        response.TrySetResult(new UploadPageResponse { Success = true });
                        return;
                    }

                    if (BlockUploads)
                    {
                        FirstUploadStarted.TrySetResult();
                        await ReleaseUploads.Task;
                    }

                    int pageIndex = chunks[0].PageIndex;
                    // Capture the per-page metadata: the final chunk is the only legitimate carrier.
                    ProtoPageUpscaleMetadata? finalMetadata = chunks[
                        chunks.Count - 1
                    ].PageUpscaleMetadata;
                    int metadataChunkCount = chunks.Count(c => c.PageUpscaleMetadata is not null);
                    lock (_uploadLock)
                    {
                        UploadEngineIdentities.Add(chunks[0].EngineIdentity);
                        UploadChunkAttemptIds.AddRange(chunks.Select(c => c.AttemptId));
                        if (finalMetadata is not null)
                        {
                            UploadMetadataByPage[pageIndex] = finalMetadata;
                        }

                        // A message field has no generated Has* property; presence is the null check.
                        ChunksCarryingMetadata += metadataChunkCount;
                    }
                    OnUploadPage?.Invoke(pageIndex);
                    if (
                        ExpectedUploadAttemptId is string expected
                        && chunks[0].AttemptId != expected
                    )
                    {
                        response.TrySetResult(
                            new UploadPageResponse
                            {
                                Success = false,
                                Message = "stale attempt",
                                Terminal = false,
                            }
                        );
                        return;
                    }

                    if (FailUploadForPage.Contains(pageIndex))
                    {
                        response.TrySetResult(
                            new UploadPageResponse
                            {
                                Success = false,
                                Message = "simulated rejection",
                                Terminal = true,
                            }
                        );
                        return;
                    }

                    if (RestartUploadForPage.Contains(pageIndex))
                    {
                        // With the stream held open, wait until the fetch is parked inside the read before
                        // reporting the rejection, so the cancellation it triggers is guaranteed to hit an
                        // in-flight read instead of racing a page boundary.
                        if (HoldFetchAfterFirstPage)
                        {
                            await FetchHeld.Task;
                        }

                        response.TrySetResult(
                            new UploadPageResponse
                            {
                                Success = false,
                                Message = "simulated restart",
                                Terminal = false,
                            }
                        );
                        return;
                    }

                    byte[] pageBytes = chunks
                        .Where(c => !c.Chunk.IsEmpty)
                        .SelectMany(c => c.Chunk.ToByteArray())
                        .ToArray();
                    bool shouldAssemble = false;
                    lock (_uploadLock)
                    {
                        Uploaded[pageIndex] = pageBytes;
                        Completed.Add(pageIndex);
                        if (!_assembled && Completed.Count >= Pages.Count)
                        {
                            _assembled = true;
                            shouldAssemble = true;
                        }
                    }

                    if (shouldAssemble)
                    {
                        Assemble();
                    }

                    response.TrySetResult(new UploadPageResponse { Success = true });
                },
                onWrite: async (chunk, cancellationToken) =>
                {
                    if (HoldUploadWriteForPage is int held && chunk.PageIndex == held)
                    {
                        UploadWriteHeld.TrySetResult();
                        await HoldUntilCancelledAsync(cancellationToken);
                    }
                }
            );

            return new AsyncClientStreamingCall<UploadPageChunk, UploadPageResponse>(
                writer,
                response.Task,
                Task.FromResult(new Metadata()),
                () => Status.DefaultSuccess,
                () => new Metadata(),
                () => { }
            );
        }

        private void Assemble()
        {
            using ZipArchive source = ZipFile.OpenRead(_sourcePath);
            using ZipArchive output = ZipFile.Open(_destinationPath, ZipArchiveMode.Create);
            foreach (ZipArchiveEntry entry in source.Entries)
            {
                if (string.IsNullOrEmpty(entry.Name))
                {
                    continue;
                }

                PageDescriptor? page = Pages.FirstOrDefault(p => p.SourceName == entry.FullName);
                if (page is not null && Uploaded.TryGetValue(page.Index, out byte[]? bytes))
                {
                    ZipArchiveEntry outputEntry = output.CreateEntry(page.OutputName);
                    using Stream target = outputEntry.Open();
                    target.Write(bytes);
                }
                else
                {
                    ZipArchiveEntry outputEntry = output.CreateEntry(entry.FullName);
                    using Stream input = entry.Open();
                    using Stream target = outputEntry.Open();
                    input.CopyTo(target);
                }
            }
        }

        private static AsyncUnaryCall<T> Unary<T>(T value) =>
            new(
                Task.FromResult(value),
                Task.FromResult(new Metadata()),
                () => Status.DefaultSuccess,
                () => new Metadata(),
                () => { }
            );

        private AsyncServerStreamingCall<PageChunk> ServerStream(IEnumerable<PageChunk> chunks) =>
            new(
                new FakeAsyncStreamReader<PageChunk>(
                    chunks,
                    holdAfter: chunk => HoldFetchAfterFirstPage && chunk.IsLast,
                    hold: HoldFetchUntilReleased
                ),
                Task.FromResult(new Metadata()),
                () => Status.DefaultSuccess,
                () => new Metadata(),
                () => { }
            );

        private async Task HoldFetchUntilReleased(CancellationToken cancellationToken)
        {
            FetchHeld.TrySetResult();
            await ReleaseFetch.Task.WaitAsync(cancellationToken);
        }

        private static async Task HoldUntilCancelledAsync(CancellationToken cancellationToken)
        {
            // RunContinuationsAsynchronously is deliberately NOT set: the continuation must run
            // inline on the thread that cancels the token, so the awaiting upload faults inside the
            // sibling's cancellation before that sibling rethrows its own failure.
            var cancelled = new TaskCompletionSource(TaskCreationOptions.None);
            using CancellationTokenRegistration registration = cancellationToken.Register(
                static state => ((TaskCompletionSource)state!).TrySetCanceled(),
                cancelled
            );
            try
            {
                await cancelled.Task;
            }
            catch (OperationCanceledException)
            {
                // grpc-dotnet reports a cancelled client write as RpcException(StatusCode.Cancelled),
                // a faulted task rather than a canceled one, so mirror that shape.
                throw new RpcException(
                    new Status(StatusCode.Cancelled, "Call canceled by the client.")
                );
            }
        }
    }

    private sealed class FakeAsyncStreamReader<T> : IAsyncStreamReader<T>
    {
        private readonly IEnumerator<T> _items;
        private readonly Func<T, bool>? _holdAfter;
        private readonly Func<CancellationToken, Task>? _hold;
        private bool _holdBeforeNext;

        public FakeAsyncStreamReader(
            IEnumerable<T> items,
            Func<T, bool>? holdAfter = null,
            Func<CancellationToken, Task>? hold = null
        )
        {
            _items = items.GetEnumerator();
            _holdAfter = holdAfter;
            _hold = hold;
        }

        public T Current { get; private set; } = default!;

        public async Task<bool> MoveNext(CancellationToken cancellationToken)
        {
            // The hold runs before pulling the next item, i.e. after the previous item (the page's
            // terminating chunk) has already been delivered, which is where a real stream sits while
            // an upload failure cancels the in-flight read.
            if (_holdBeforeNext)
            {
                _holdBeforeNext = false;
                try
                {
                    await _hold!(cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    // grpc-dotnet surfaces a client-side call cancellation from the stream as
                    // RpcException(StatusCode.Cancelled) ("Call canceled by the client"), not as an
                    // OperationCanceledException, so the fake reports the same shape.
                    throw new RpcException(
                        new Status(StatusCode.Cancelled, "Call canceled by the client.")
                    );
                }
            }

            if (!_items.MoveNext())
            {
                return false;
            }

            Current = _items.Current;
            _holdBeforeNext = _holdAfter?.Invoke(Current) ?? false;
            return true;
        }
    }

    private sealed class FakeClientStreamWriter<T> : IClientStreamWriter<T>
    {
        private readonly List<T> _items = new();
        private readonly Func<List<T>, Task> _onComplete;
        private readonly Func<T, CancellationToken, Task>? _onWrite;

        public FakeClientStreamWriter(
            Func<List<T>, Task> onComplete,
            Func<T, CancellationToken, Task>? onWrite = null
        )
        {
            _onComplete = onComplete;
            _onWrite = onWrite;
        }

        public WriteOptions? WriteOptions { get; set; }

        public Task WriteAsync(T message)
        {
            _items.Add(message);
            return Task.CompletedTask;
        }

        async Task IAsyncStreamWriter<T>.WriteAsync(T message, CancellationToken cancellationToken)
        {
            // The real grpc-dotnet writer implements the token overload; mirror it so the test
            // exercises the same path instead of the default interface method that throws.
            cancellationToken.ThrowIfCancellationRequested();
            if (_onWrite is not null)
            {
                await _onWrite(message, cancellationToken);
            }

            await WriteAsync(message);
        }

        public Task CompleteAsync() => _onComplete(_items);
    }
}
