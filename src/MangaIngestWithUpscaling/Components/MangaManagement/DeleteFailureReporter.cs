using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Services.ChapterManagement;
using MangaIngestWithUpscaling.Shared;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Logging;
using MudBlazor;

namespace MangaIngestWithUpscaling.Components.MangaManagement;

/// <summary>
///     Reports a not fully successful chapter or manga deletion to the log and the user, one
///     localized error per failed row or preserved/failed file. Shared by the live chapter list and
///     the manga delete dialog so every deletion surface reports the same detailed outcomes instead
///     of a generic failure message.
/// </summary>
internal static class DeleteFailureReporter
{
    public static void ReportChapterFailure(
        IStringLocalizer<SharedResource> localizer,
        ILogger logger,
        ISnackbar snackbar,
        ChapterDeletionResult result
    )
    {
        if (result.Succeeded)
        {
            return;
        }

        bool reported = false;
        if (!result.RowRemoved || result.Error is not null)
        {
            string reason = result.Error ?? localizer["Error_RowNotRemoved"];
            logger.LogError(
                "Failed to delete chapter {ChapterId}: {Reason}",
                result.ChapterId,
                reason
            );
            snackbar.Add(
                string.Format(localizer["Error_DeleteChapter"], result.ChapterId, reason),
                Severity.Error
            );
            reported = true;
        }

        if (ReportChapterFileFailures(localizer, logger, snackbar, result))
        {
            reported = true;
        }

        if (!reported)
        {
            string reason = localizer["Error_UnknownFailure"];
            logger.LogError(
                "Failed to delete chapter {ChapterId}: {Reason}",
                result.ChapterId,
                reason
            );
            snackbar.Add(
                string.Format(localizer["Error_DeleteChapter"], result.ChapterId, reason),
                Severity.Error
            );
        }
    }

    public static void ReportChapterException(
        IStringLocalizer<SharedResource> localizer,
        ILogger logger,
        ISnackbar snackbar,
        Chapter chapter,
        Exception exception
    )
    {
        logger.LogError(exception, "Failed to delete chapter {ChapterId}", chapter.Id);
        snackbar.Add(
            string.Format(localizer["Error_DeleteChapter"], chapter.Id, exception.Message),
            Severity.Error
        );
    }

    public static void ReportUpscaledFileFailure(
        IStringLocalizer<SharedResource> localizer,
        ILogger logger,
        ISnackbar snackbar,
        Chapter chapter,
        UpscaledFileDeletionResult result
    )
    {
        if (result.Succeeded)
        {
            return;
        }

        string kind = localizer["FileKind_Upscaled"];
        string status = GetFileStatusText(localizer, result.Status);
        string reason = result.Reason ?? localizer["Error_NoReason"];
        logger.LogError(
            "Failed to delete {Kind} file {Path} for chapter {ChapterId} ({Status}): {Reason}",
            kind,
            result.Path,
            chapter.Id,
            status,
            reason
        );
        snackbar.Add(
            string.Format(localizer["Error_DeleteFile"], kind, chapter.Id, status, reason),
            Severity.Error
        );
    }

    public static void ReportUpscaledFileException(
        IStringLocalizer<SharedResource> localizer,
        ILogger logger,
        ISnackbar snackbar,
        Chapter chapter,
        Exception exception
    )
    {
        logger.LogError(
            exception,
            "Failed to delete upscaled file of Chapter {ChapterId}",
            chapter.Id
        );
        string kind = localizer["FileKind_Upscaled"];
        string status = localizer["FileStatus_Failed"];
        snackbar.Add(
            string.Format(
                localizer["Error_DeleteFile"],
                kind,
                chapter.Id,
                status,
                exception.Message
            ),
            Severity.Error
        );
    }

    public static void ReportMangaFailure(
        IStringLocalizer<SharedResource> localizer,
        ILogger logger,
        ISnackbar snackbar,
        MangaDeletionResult result
    )
    {
        if (result.Succeeded)
        {
            return;
        }

        bool mangaFailure = !result.RowRemoved || result.Error is not null;
        bool reported = false;
        if (mangaFailure)
        {
            string reason = result.Error ?? localizer["Error_MangaRowNotRemoved"];
            logger.LogError("Failed to delete manga {MangaId}: {Reason}", result.MangaId, reason);
            snackbar.Add(
                string.Format(localizer["Error_DeleteManga"], result.MangaId, reason),
                Severity.Error
            );
            reported = true;
        }

        foreach (ChapterDeletionResult chapter in result.Chapters)
        {
            if (chapter.Succeeded)
            {
                continue;
            }

            if (mangaFailure)
            {
                // When the manga row itself failed to save the service stamps every chapter
                // result with RowRemoved=false; repeating that same row-not-removed error for
                // each chapter would bury the manga failure under N duplicate snackbars. Still
                // report any genuinely distinct per-file outcome.
                if (ReportChapterFileFailures(localizer, logger, snackbar, chapter))
                {
                    reported = true;
                }
            }
            else
            {
                ReportChapterFailure(localizer, logger, snackbar, chapter);
                reported = true;
            }
        }

        if (!reported)
        {
            string reason = localizer["Error_UnknownFailure"];
            logger.LogError("Failed to delete manga {MangaId}: {Reason}", result.MangaId, reason);
            snackbar.Add(
                string.Format(localizer["Error_DeleteManga"], result.MangaId, reason),
                Severity.Error
            );
        }
    }

    private static bool ReportChapterFileFailures(
        IStringLocalizer<SharedResource> localizer,
        ILogger logger,
        ISnackbar snackbar,
        ChapterDeletionResult result
    )
    {
        bool reported = false;
        foreach (ChapterFileDeletionResult file in result.Files)
        {
            if (!file.Preserved)
            {
                continue;
            }

            string kind =
                file.Kind == ChapterDeletionFileKind.Normal
                    ? localizer["FileKind_Normal"]
                    : localizer["FileKind_Upscaled"];
            string status = GetFileStatusText(localizer, file.Status);
            string reason = file.Reason ?? localizer["Error_NoReason"];
            logger.LogError(
                "Failed to delete {Kind} file {Path} for chapter {ChapterId} ({Status}): {Reason}",
                kind,
                file.Path,
                result.ChapterId,
                status,
                reason
            );
            snackbar.Add(
                string.Format(
                    localizer["Error_DeleteFile"],
                    kind,
                    result.ChapterId,
                    status,
                    reason
                ),
                Severity.Error
            );
            reported = true;
        }

        return reported;
    }

    private static string GetFileStatusText(
        IStringLocalizer<SharedResource> localizer,
        ChapterFileDeletionStatus status
    ) =>
        status switch
        {
            ChapterFileDeletionStatus.PreservedRefused => localizer["FileStatus_PreservedRefused"],
            ChapterFileDeletionStatus.PreservedForRecovery => localizer[
                "FileStatus_PreservedForRecovery"
            ],
            _ => localizer["FileStatus_Failed"],
        };
}
