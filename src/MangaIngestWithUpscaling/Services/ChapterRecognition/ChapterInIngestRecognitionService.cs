using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Services.LibraryFiltering;
using MangaIngestWithUpscaling.Shared.Constants;
using MangaIngestWithUpscaling.Shared.Helpers;
using MangaIngestWithUpscaling.Shared.Services.ChapterRecognition;
using MangaIngestWithUpscaling.Shared.Services.MetadataHandling;

namespace MangaIngestWithUpscaling.Services.ChapterRecognition;

/// <inheritdoc />
[RegisterScoped]
public class ChapterInIngestRecognitionService(
    IMetadataHandlingService metadataExtractionService,
    ILibraryFilteringService filteringService,
    ILogger<ChapterInIngestRecognitionService> logger,
    int? maxDegreeOfParallelism = null
) : IChapterInIngestRecognitionService
{
    private const string IgnoredNoComicInfo =
        "no ComicInfo.xml and no parent folder to derive a series from";

    private const string IgnoredEmptySeries =
        "ComicInfo.xml has no <Series> and no parent folder to derive one from";

    /// <summary>
    ///     How many candidates may be inspected (archive open + metadata read) at once. Uncapped
    ///     parallelism let a large library open every CBZ simultaneously; the default stays within
    ///     the processor count and a configured value is never allowed below one.
    /// </summary>
    private readonly int _maxDegreeOfParallelism = Math.Max(
        1,
        maxDegreeOfParallelism ?? Math.Clamp(Environment.ProcessorCount, 1, 8)
    );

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
                    List<IngestCandidate> candidates = EnumerateCandidates(
                        ingestPath,
                        cancellationToken
                    );

                    var parallelOptions = new ParallelOptions
                    {
                        CancellationToken = cancellationToken,
                        MaxDegreeOfParallelism = _maxDegreeOfParallelism,
                    };

                    await Parallel.ForEachAsync(
                        candidates,
                        parallelOptions,
                        async (candidate, ct) =>
                        {
                            FoundChapter? foundChapter = null;
                            try
                            {
                                ComicInfoReadResult comicInfo =
                                    candidate.StorageType == ChapterStorageType.Cbz
                                        ? await metadataExtractionService.ReadComicInfoAsync(
                                            candidate.FullPath
                                        )
                                    : candidate.ComicInfoPath is { } comicInfoPath
                                        ? await metadataExtractionService.ReadComicInfoAsync(
                                            comicInfoPath
                                        )
                                    : default;

                                // ComicInfo wins when it is usable; otherwise the path supplies the
                                // values, which is what lets bare archives be normalised on ingest.
                                ExtractedMetadata? metadata = ResolveMetadata(
                                    comicInfo,
                                    candidate.StorageType,
                                    candidate.RelativePath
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
                                        candidate.FullPath,
                                        reason
                                    );
                                    return;
                                }

                                foundChapter = new FoundChapter(
                                    candidate.FileName,
                                    candidate.RelativePath,
                                    candidate.StorageType,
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
                            catch (OperationCanceledException)
                                when (ct.IsCancellationRequested
                                    || cancellationToken.IsCancellationRequested
                                )
                            {
                                throw;
                            }
                            catch (Exception ex)
                            {
                                // Don't let one bad file stop the whole process.
                                logger.LogError(
                                    ex,
                                    "Failed to process file {File}",
                                    candidate.FullPath
                                );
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
            : IngestPathMetadataDeriver.TryDeriveFromChapterFolderPath(relativePath);
    }

    /// <summary>
    /// One recursive listing pass over the ingest root: every .cbz file plus one chapter per image
    /// folder. No file is opened here.
    /// </summary>
    private static List<IngestCandidate> EnumerateCandidates(
        string ingestPath,
        CancellationToken cancellationToken
    )
    {
        var cbzFiles = new List<string>();
        var folders = new List<FolderNode>();
        Walk(new DirectoryInfo(ingestPath), string.Empty, 0, cbzFiles, folders, cancellationToken);

        var selectedFolders = new List<IngestCandidate>();
        var selectedPaths = new HashSet<string>(StringComparer.Ordinal);
        // Shallowest first, so an ancestor chapter folder suppresses its nested sub-folders.
        foreach (FolderNode folder in folders.OrderBy(node => node.Depth))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!folder.SubtreeHasImage)
            {
                continue;
            }

            // A folder at the ingest root has no series folder above it, so only its own ComicInfo
            // can name the series. A folder inside a series folder always can.
            bool canNameSeries = folder.Depth >= 2 || (folder.Depth == 1 && folder.HasComicInfo);
            if (!canNameSeries || HasSelectedAncestor(folder.RelativePath, selectedPaths))
            {
                continue;
            }

            selectedPaths.Add(folder.RelativePath);
            string folderName = Path.GetFileName(folder.RelativePath);
            selectedFolders.Add(
                new IngestCandidate(
                    folder.FullPath,
                    folder.RelativePath,
                    // The final artifact is the folder converted to a cbz; naming it now keeps the
                    // rename rules and the target path working on the pre-conversion record.
                    folderName + ".cbz",
                    ChapterStorageType.Folder,
                    folder.HasComicInfo ? Path.Combine(folder.FullPath, "ComicInfo.xml") : null
                )
            );
        }

        var candidates = new List<IngestCandidate>(cbzFiles.Count + selectedFolders.Count);
        foreach (string cbzFile in cbzFiles)
        {
            candidates.Add(
                new IngestCandidate(
                    cbzFile,
                    Path.GetRelativePath(ingestPath, cbzFile),
                    Path.GetFileName(cbzFile),
                    ChapterStorageType.Cbz,
                    null
                )
            );
        }

        candidates.AddRange(selectedFolders);
        return candidates;
    }

    private static bool Walk(
        DirectoryInfo directory,
        string relativePath,
        int depth,
        List<string> cbzFiles,
        List<FolderNode> folders,
        CancellationToken cancellationToken
    )
    {
        cancellationToken.ThrowIfCancellationRequested();

        bool hasDirectImage = false;
        bool hasComicInfo = false;
        var subdirectories = new List<DirectoryInfo>();

        try
        {
            foreach (FileSystemInfo entry in directory.EnumerateFileSystemInfos())
            {
                if (IsExcludedEntryName(entry.Name))
                {
                    // Safety artifacts, stale replacement temps and legacy partial staging files
                    // belong to an interrupted publish or recovery flow, never a chapter. Skipping
                    // the whole entry keeps both the artifact and any directory it sits in out of
                    // recognition.
                    continue;
                }

                if (entry is DirectoryInfo child)
                {
                    // Never follow links: a linked folder must not become a chapter.
                    if (child.LinkTarget is null)
                    {
                        subdirectories.Add(child);
                    }
                }
                else if (entry is FileInfo file)
                {
                    if (ImageConstants.IsSupportedImageExtension(file.Extension))
                    {
                        hasDirectImage = true;
                    }
                    else if (file.Name == "ComicInfo.xml")
                    {
                        hasComicInfo = true;
                    }
                    else if (file.Name.EndsWith(".cbz", StringComparison.Ordinal))
                    {
                        cbzFiles.Add(file.FullName);
                    }
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // An unreadable directory is skipped; one bad subtree must not stop the sweep.
            return false;
        }

        bool subtreeHasImage = hasDirectImage;
        foreach (DirectoryInfo child in subdirectories)
        {
            string childRelativePath =
                relativePath.Length == 0 ? child.Name : Path.Combine(relativePath, child.Name);
            subtreeHasImage |= Walk(
                child,
                childRelativePath,
                depth + 1,
                cbzFiles,
                folders,
                cancellationToken
            );
        }

        folders.Add(
            new FolderNode(directory.FullName, relativePath, depth, hasComicInfo, subtreeHasImage)
        );
        return subtreeHasImage;
    }

    private static bool IsExcludedEntryName(string name) =>
        name.StartsWith(TempSiblingPath.SafetyTempPrefix, StringComparison.Ordinal)
        || TempSiblingPath.IsReplacementName(name)
        || TempSiblingPath.IsLegacyPartialName(name);

    private static bool HasSelectedAncestor(string relativePath, HashSet<string> selectedPaths)
    {
        string? ancestor = Path.GetDirectoryName(relativePath);
        while (!string.IsNullOrEmpty(ancestor))
        {
            if (selectedPaths.Contains(ancestor))
            {
                return true;
            }

            ancestor = Path.GetDirectoryName(ancestor);
        }

        return false;
    }

    private readonly record struct IngestCandidate(
        string FullPath,
        string RelativePath,
        string FileName,
        ChapterStorageType StorageType,
        string? ComicInfoPath
    );

    private sealed record FolderNode(
        string FullPath,
        string RelativePath,
        int Depth,
        bool HasComicInfo,
        bool SubtreeHasImage
    );
}
