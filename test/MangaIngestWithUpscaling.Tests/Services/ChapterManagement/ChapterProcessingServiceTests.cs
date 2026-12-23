using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Helpers;
using MangaIngestWithUpscaling.Services.ChapterManagement;
using MangaIngestWithUpscaling.Shared.Data.LibraryManagement;
using MangaIngestWithUpscaling.Shared.Helpers;
using MangaIngestWithUpscaling.Shared.Services.FileSystem;
using MangaIngestWithUpscaling.Shared.Services.Upscaling;
using MangaIngestWithUpscaling.Tests.Infrastructure;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Logging;
using NSubstitute;

namespace MangaIngestWithUpscaling.Tests.Services.ChapterManagement;

public class ChapterProcessingServiceTests : IAsyncDisposable
{
    private readonly TestDatabase _database;
    private readonly ApplicationDbContext _dbContext;
    private readonly string _tempRoot;

    public ChapterProcessingServiceTests()
    {
        _database = TestDatabaseFactory.Create();
        _dbContext = _database.CreateContext();
        _tempRoot = Directory.CreateTempSubdirectory("chapter-processing-cancel-").FullName;
    }

    public async ValueTask DisposeAsync()
    {
        await _dbContext.DisposeAsync();
        await _database.DisposeAsync();
        if (Directory.Exists(_tempRoot))
        {
            Directory.Delete(_tempRoot, true);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task FindOrCreateUpscalerProfileAsync_CanceledToken_ThrowsOperationCanceledWithoutErrorLog()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cancellation.Cancel();
        var logger = new CapturingLogger<ChapterProcessingService>();
        ChapterProcessingService service = CreateService(
            _dbContext,
            new GenericFileSystem(),
            logger
        );

        OperationCanceledException exception =
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                service.FindOrCreateUpscalerProfileAsync(
                    new UpscalerProfileJsonDto
                    {
                        Name = "Profile",
                        UpscalerMethod = UpscalerMethod.MangaJaNai,
                        ScalingFactor = 2,
                        CompressionFormat = CompressionFormat.Png,
                        Quality = 90,
                    },
                    cancellation.Token
                )
            );

        Assert.Equal(cancellation.Token, exception.CancellationToken);
        Assert.DoesNotContain(logger.Entries, entry => entry.Level == LogLevel.Error);
        Assert.DoesNotContain(logger.Entries, entry =>
            entry.Message.Contains(
                "Error finding or creating upscaler profile",
                StringComparison.Ordinal
            )
        );
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task FindOrCreateUpscalerProfileAsync_DatabaseFault_LogsErrorAndReturnsNull()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using ApplicationDbContext disposed = _database.CreateContext();
        await disposed.DisposeAsync();
        var logger = new CapturingLogger<ChapterProcessingService>();
        ChapterProcessingService service = CreateService(disposed, new GenericFileSystem(), logger);

        UpscalerProfile? profile = await service.FindOrCreateUpscalerProfileAsync(
            new UpscalerProfileJsonDto
            {
                Name = "Profile",
                UpscalerMethod = UpscalerMethod.MangaJaNai,
                ScalingFactor = 2,
                CompressionFormat = CompressionFormat.Png,
                Quality = 90,
            },
            ct
        );

        Assert.Null(profile);
        Assert.Contains(logger.Entries, entry =>
            entry.Level == LogLevel.Error
            && entry.Message.Contains(
                "Error finding or creating upscaler profile for Profile",
                StringComparison.Ordinal
            )
        );
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task MoveUpscaledFileToLibrary_CancelDuringMove_PropagatesWithoutErrorLog()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Library library = await SeedLibraryAsync(_dbContext, "cancel-move");
        string sourcePath = await WriteSourceAsync("cancel-move");
        string targetRelative = Path.Combine("Series", "Chapter 1.cbz");
        string targetPath = Path.Combine(library.UpscaledLibraryPath!, targetRelative);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var fileSystem = new CancelingMoveFileSystem(cancellation);
        var logger = new CapturingLogger<ChapterProcessingService>();
        ChapterProcessingService service = CreateService(_dbContext, fileSystem, logger);

        OperationCanceledException exception =
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                Task.Run(
                    () =>
                        service.MoveUpscaledFileToLibrary(
                            sourcePath,
                            library,
                            targetRelative,
                            cancellation.Token
                        ),
                    ct
                )
            );

        Assert.Equal(cancellation.Token, exception.CancellationToken);
        Assert.Equal(1, fileSystem.MoveAttempts);
        Assert.True(File.Exists(sourcePath));
        Assert.False(File.Exists(targetPath));
        Assert.False(LibraryArchiveMutationGate.IsTracked(library.NotUpscaledLibraryPath!));
        Assert.False(LibraryArchiveMutationGate.IsTracked(library.UpscaledLibraryPath!));
        Assert.DoesNotContain(logger.Entries, entry => entry.Level == LogLevel.Error);
        Assert.DoesNotContain(logger.Entries, entry =>
            entry.Message.Contains("Failed to move upscaled file", StringComparison.Ordinal)
        );
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task MoveUpscaledFileToLibrary_MoveFailure_LogsErrorAndRethrows()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Library library = await SeedLibraryAsync(_dbContext, "fail-move");
        string sourcePath = await WriteSourceAsync("fail-move");
        string targetRelative = Path.Combine("Series", "Chapter 1.cbz");
        string targetPath = Path.Combine(library.UpscaledLibraryPath!, targetRelative);
        var moveFailure = new IOException("simulated move failure");
        var fileSystem = new ThrowingMoveFileSystem(moveFailure);
        var logger = new CapturingLogger<ChapterProcessingService>();
        ChapterProcessingService service = CreateService(_dbContext, fileSystem, logger);

        IOException exception = await Assert.ThrowsAsync<IOException>(() =>
            Task.Run(
                () => service.MoveUpscaledFileToLibrary(sourcePath, library, targetRelative, ct),
                ct
            )
        );

        Assert.Same(moveFailure, exception);
        Assert.True(File.Exists(sourcePath));
        Assert.False(File.Exists(targetPath));
        Assert.False(LibraryArchiveMutationGate.IsTracked(library.NotUpscaledLibraryPath!));
        Assert.False(LibraryArchiveMutationGate.IsTracked(library.UpscaledLibraryPath!));
        Assert.Contains(logger.Entries, entry =>
            entry.Level == LogLevel.Error
            && entry.Message.Contains("Failed to move upscaled file from", StringComparison.Ordinal)
            && ReferenceEquals(entry.Exception, moveFailure)
        );
    }

    private async Task<Library> SeedLibraryAsync(ApplicationDbContext db, string name)
    {
        string notUpscaledRoot = Path.Combine(_tempRoot, name, "regular");
        string upscaledRoot = Path.Combine(_tempRoot, name, "upscaled");
        Directory.CreateDirectory(notUpscaledRoot);
        Directory.CreateDirectory(upscaledRoot);
        var library = new Library
        {
            Name = name,
            NotUpscaledLibraryPath = notUpscaledRoot,
            UpscaledLibraryPath = upscaledRoot,
        };
        db.Libraries.Add(library);
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        return library;
    }

    private async Task<string> WriteSourceAsync(string name)
    {
        string sourcePath = Path.Combine(_tempRoot, name, "ingest", "Chapter 1.cbz");
        Directory.CreateDirectory(Path.GetDirectoryName(sourcePath)!);
        await File.WriteAllTextAsync(
            sourcePath,
            "upscaled-source-bytes",
            TestContext.Current.CancellationToken
        );
        return sourcePath;
    }

    private ChapterProcessingService CreateService(
        ApplicationDbContext db,
        IFileSystem fileSystem,
        ILogger<ChapterProcessingService> logger
    ) =>
        new(
            db,
            Substitute.For<IUpscalerJsonHandlingService>(),
            fileSystem,
            Substitute.For<IStringLocalizer<ChapterProcessingService>>(),
            logger,
            new TestDbContextFactory(_database)
        );

    private sealed class CancelingMoveFileSystem(CancellationTokenSource cancellation) : IFileSystem
    {
        private readonly GenericFileSystem _inner = new();

        public int MoveAttempts { get; private set; }

        public void Move(string sourceFileName, string destFileName) =>
            Move(sourceFileName, destFileName, overwrite: false);

        public void Move(string sourceFileName, string destFileName, bool overwrite)
        {
            MoveAttempts++;
            cancellation.Cancel();
            throw new OperationCanceledException(cancellation.Token);
        }

        public void CreateDirectory(string path) => _inner.CreateDirectory(path);

        public void ApplyPermissions(string path) => _inner.ApplyPermissions(path);

        public bool FileExists(string path) => _inner.FileExists(path);
    }

    private sealed class ThrowingMoveFileSystem(Exception failure) : IFileSystem
    {
        private readonly GenericFileSystem _inner = new();

        public void Move(string sourceFileName, string destFileName) =>
            Move(sourceFileName, destFileName, overwrite: false);

        public void Move(string sourceFileName, string destFileName, bool overwrite) =>
            throw failure;

        public void CreateDirectory(string path) => _inner.CreateDirectory(path);

        public void ApplyPermissions(string path) => _inner.ApplyPermissions(path);

        public bool FileExists(string path) => _inner.FileExists(path);
    }

    private sealed class CapturingLogger<T> : ILogger<T>
    {
        private readonly object _sync = new();
        private readonly List<(LogLevel Level, string Message, Exception? Exception)> _entries = [];

        public IReadOnlyList<(LogLevel Level, string Message, Exception? Exception)> Entries
        {
            get
            {
                lock (_sync)
                {
                    return _entries.ToList();
                }
            }
        }

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter
        )
        {
            string message = formatter(state, exception);
            lock (_sync)
            {
                _entries.Add((logLevel, message, exception));
            }
        }
    }
}
