using MangaIngestWithUpscaling.Services.ChapterManagement;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Logging;
using MudBlazor;

namespace MangaIngestWithUpscaling.Components.MangaManagement;

/// <summary>
///     Reports a not fully successful chapter or manga deletion to the log and the user, one
///     localized error per failed row or preserved/failed file. Used by the delete dialogs so both
///     surface every outcome that did not fully succeed instead of closing as a success.
/// </summary>
internal static class DeleteDialogFailureReporter
{
    public static void ReportChapterFailure(
        IStringLocalizer localizer,
        ILogger logger,
        ISnackbar snackbar,
        ChapterDeletionResult result
    )
    {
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

    public static void ReportMangaFailure(
        IStringLocalizer localizer,
        ILogger logger,
        ISnackbar snackbar,
        MangaDeletionResult result
    )
    {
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
        IStringLocalizer localizer,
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
            string status = localizer[
                file.Status switch
                {
                    ChapterFileDeletionStatus.PreservedRefused => "FileStatus_PreservedRefused",
                    ChapterFileDeletionStatus.PreservedForRecovery =>
                        "FileStatus_PreservedForRecovery",
                    _ => "FileStatus_Failed",
                }
            ];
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
}
