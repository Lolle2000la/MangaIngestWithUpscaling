using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Services.LibraryFiltering;
using MangaIngestWithUpscaling.Shared.Services.ChapterRecognition;
using MangaIngestWithUpscaling.Shared.Services.MetadataHandling;

namespace MangaIngestWithUpscaling.Services.ChapterRecognition;

/// <inheritdoc />
[RegisterScoped]
public class ChapterInIngestRecognitionService(
    IMetadataHandlingService metadataExtractionService,
    ILibraryFilteringService filteringService,
    ILogger<ChapterInIngestRecognitionService> logger
) : IChapterInIngestRecognitionService
{
    private const string IgnoredNoComicInfo =
        "no ComicInfo.xml and no parent folder to derive a series from";

    private const string IgnoredEmptySeries =
        "ComicInfo.xml has no <Series> and no parent folder to derive one from";

    /// <inheritdoc />
    public async IAsyncEnumerable<FoundChapter> FindAllChaptersAt(
        string ingestPath,
        IReadOnlyList<LibraryFilterRule>? libraryFilterRules = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default
    )
    {
        var channel = Channel.CreateUnbounded<FoundChapter>();
        var ignoredReasons = new ConcurrentDictionary<string, int>(StringComparer.Ordinal);

        _ = Task.Run(
            async () =>
            {
                try
                {
                    var files = Directory
                        .EnumerateFiles(ingestPath, "*.*", SearchOption.AllDirectories)
                        .Where(f => f.EndsWith(".cbz") || f.EndsWith("ComicInfo.xml"));

                    var parallelOptions = new ParallelOptions
                    {
                        CancellationToken = cancellationToken,
                    };

                    await Parallel.ForEachAsync(
                        files,
                        parallelOptions,
                        async (file, ct) =>
                        {
                            FoundChapter? foundChapter = null;
                            try
                            {
                                var relativePath = Path.GetRelativePath(ingestPath, file);
                                var storageType = file.EndsWith(".cbz")
                                    ? ChapterStorageType.Cbz
                                    : ChapterStorageType.Folder;

                                ComicInfoReadResult comicInfo =
                                    await metadataExtractionService.ReadComicInfoAsync(file);

                                // ComicInfo wins when it is usable; otherwise the path supplies the
                                // values, which is what lets bare archives be normalised on ingest.
                                ExtractedMetadata? metadata = ResolveMetadata(
                                    comicInfo,
                                    storageType,
                                    relativePath
                                );

                                if (metadata == null)
                                {
                                    // Neither source can name the series, so this is not a chapter. Leave
                                    // the file untouched so a later policy can pick it up; count it for
                                    // the single summary instead of warning per file.
                                    string reason = comicInfo.HasComicInfo
                                        ? IgnoredEmptySeries
                                        : IgnoredNoComicInfo;
                                    ignoredReasons.AddOrUpdate(reason, 1, (_, count) => count + 1);
                                    logger.LogDebug(
                                        "Ignoring {File} at ingest: {Reason}",
                                        file,
                                        reason
                                    );
                                    return;
                                }

                                foundChapter = new FoundChapter(
                                    Path.GetFileName(file),
                                    relativePath,
                                    storageType,
                                    metadata
                                );

                                if (
                                    libraryFilterRules is { Count: > 0 }
                                    && filteringService.FilterChapter(
                                        foundChapter,
                                        libraryFilterRules
                                    )
                                )
                                {
                                    foundChapter = null;
                                }
                            }
                            catch (Exception ex)
                            {
                                // Don't let one bad file stop the whole process.
                                logger.LogError(ex, "Failed to process file {File}", file);
                            }

                            if (foundChapter != null)
                            {
                                await channel.Writer.WriteAsync(foundChapter, ct);
                            }
                        }
                    );

                    int ignoredCount = ignoredReasons.Values.Sum();
                    if (ignoredCount > 0)
                    {
                        logger.LogInformation(
                            "Ingest recognition ignored {Count} file(s) without usable metadata: {Reasons}",
                            ignoredCount,
                            string.Join(
                                "; ",
                                ignoredReasons
                                    .OrderBy(pair => pair.Key, StringComparer.Ordinal)
                                    .Select(pair => $"{pair.Value} {pair.Key}")
                            )
                        );
                    }
                }
                catch (OperationCanceledException)
                {
                    // The operation was cancelled, we can just exit gracefully.
                }
                catch (Exception ex)
                {
                    logger.LogError(
                        ex,
                        "An error occurred during the chapter discovery background task."
                    );
                    channel.Writer.Complete(ex);
                }
                finally
                {
                    channel.Writer.TryComplete();
                }
            },
            cancellationToken
        );

        await foreach (var chapter in channel.Reader.ReadAllAsync(cancellationToken))
        {
            yield return chapter;
        }
    }

    private static ExtractedMetadata? ResolveMetadata(
        ComicInfoReadResult comicInfo,
        ChapterStorageType storageType,
        string relativePath
    )
    {
        if (
            comicInfo.HasComicInfo
            && comicInfo.Metadata is { } parsed
            && !string.IsNullOrWhiteSpace(parsed.Series)
        )
        {
            return parsed;
        }

        return storageType == ChapterStorageType.Cbz
            ? IngestPathMetadataDeriver.TryDeriveFromCbzPath(relativePath)
            : IngestPathMetadataDeriver.TryDeriveFromChapterFolderPath(
                Path.GetDirectoryName(relativePath) ?? string.Empty
            );
    }
}
