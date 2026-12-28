using System.Collections.Generic;
using System.Linq;
using Microsoft.Extensions.Localization;

namespace MangaIngestWithUpscaling.Tests.UI;

public class MockStringLocalizer<T> : IStringLocalizer<T>
{
    private static readonly Dictionary<string, string> _translations = new()
    {
        // SharedResource
        { "Generic_Merge", "Merge" },
        { "Generic_Cancel", "Cancel" },
        { "Generic_Save", "Save" },
        { "Generic_Create", "Create" },
        { "Generic_Refresh", "Refresh" },
        { "Generic_Move", "Move" },
        { "Generic_OK", "OK" },
        { "Yes", "Yes" },
        { "No", "No" },
        { "Error_DeleteChapter", "Error: failed to delete chapter {0}: {1}" },
        { "Error_DeleteManga", "Error: failed to delete manga {0}: {1}" },
        { "Error_DeleteFile", "Error: the {0} file of chapter {1} was not deleted ({2}): {3}" },
        { "Error_RowNotRemoved", "the chapter row was not removed" },
        { "Error_MangaRowNotRemoved", "the manga row was not removed" },
        { "Error_NoReason", "no reason was provided" },
        { "Error_UnknownFailure", "the deletion did not complete successfully" },
        { "FileKind_Normal", "original" },
        { "FileKind_Upscaled", "upscaled" },
        { "FileStatus_PreservedRefused", "preserved because deletion was refused" },
        { "FileStatus_PreservedForRecovery", "preserved for recovery" },
        { "FileStatus_Failed", "deletion failed" },
        // TaskQueues
        { "PageTitle", "Tasks" },
        { "StandardTasks", "Standard Tasks" },
        { "UpscalingTasks", "Upscaling Tasks" },
        { "Error_ClearCompleted", "Failed to clear completed tasks: {0}" },
        { "Error_ClearFailed", "Failed to clear failed tasks: {0}" },
        { "QuietHours_Paused", "Quiet hours — paused until {0}" },
        { "QuietHours_Paused_NoEnd", "Quiet hours — paused" },
        // TaskTable
        { "ClearFailed", "Clear Failed" },
        { "ClearCompleted", "Clear Completed" },
        { "Header_Name", "Name" },
        { "Header_QueuedAt", "Queued At" },
        { "Header_FinishedAt", "Finished At" },
        { "Header_Status", "Status" },
        { "Progress_Working", "Working…" },
        { "Status_Pending", "Pending" },
        { "Status_Processing", "Processing" },
        { "Status_Completed", "Completed" },
        { "Status_Failed", "Failed" },
        { "Status_Canceled", "Canceled" },
        { "Status_Remote", "Remote" },
        { "Tooltip_CancelPending", "Cancel pending task" },
        { "Status_Finalizing", "Finalizing…" },
        { "Status_Cancelling", "Cancelling…" },
        { "Status_NotCancellable", "Not cancellable" },
        // TaskQueues background-task cancel outcomes
        {
            "Error_CancelRunning",
            "The cancel request was not accepted; the task may have finished or entered a non-cancellable phase"
        },
        { "Error_CancelPending", "Failed to cancel pending task: {0}" },
        { "Error_RunNow", "Failed to move task to the front: {0}" },
        { "CancelPending_Removed", "Pending task cancelled and removed from the queue" },
        {
            "CancelPending_NotPending",
            "The task is no longer pending; it may have started or already finished. The manga stays locked until it completes."
        },
        { "CancelPending_NotCancellable", "This task cannot be cancelled while it is pending" },
        { "CancelPending_NotFound", "The task no longer exists in the queue" },
        // Manga background-task locks (Mangas, EditManga)
        { "Tooltip_MangaLocked", "A background task is modifying this manga." },
        { "Tooltip_CancelQueuedTask", "Cancel the queued task for this manga" },
        { "Rename_Queued", "Rename to \"{0}\" added to the task queue." },
        { "Error_QueuingRename", "Error: the rename could not be queued: {0}" },
        { "Text_MangaLocked", "A background task is modifying this manga." },
        { "Button_CancelQueuedTask", "Cancel queued task" },
        { "Tooltip_CancelRunningTask", "Cancel the running task for this manga" },
        { "Button_CancelRunningTask", "Cancel running task" },
        { "Text_TaskCancelling", "Cancelling…" },
        { "Text_TaskFinalizing", "Finalizing…" },
        { "CancelRunning_Requested", "Cancellation requested for the running task" },
        { "CancelRunning_NotProcessing", "The task is no longer running" },
        { "CancelRunning_NotCancellable", "This task cannot be cancelled while running" },
        { "CancelRunning_NotFound", "The task no longer exists in the queue" },
        {
            "Warning_TitleQueuedRename",
            "Saving queues a background task that moves the files and updates the metadata. The title stays unchanged until that task finishes."
        },
        // EditLibraryFilters
        { "Title", "Edit Ingest Filters" },
        {
            "Description",
            "Define filters to apply to the files in the ingest folder. Files that do not match the filters will not be ingested."
        },
        { "Header_PatternToMatch", "Pattern to match" },
        { "Header_PatternType", "Pattern Type" },
        { "Header_TargetField", "Target Field" },
        { "Header_Action", "Action" },
        // EditLibraryRenames
        { "Header_Pattern", "Pattern" },
        { "Header_Replacement", "Replacement" },
        // ChapterList
        { "Button_MergeSelected", "Merge Selected" },
        { "Button_RevertSelectedMerged", "Revert Selected" },
        { "Button_DeleteSelected", "Delete Selected" },
        { "Button_UpscaleSelected", "Upscale Selected" },
        { "Button_DeleteUpscaledSelected", "Delete Upscaled Selected" },
        { "Tooltip_MergeChapter", "Merge this chapter" },
        { "Tooltip_Merge", "Merge this chapter" },
        { "Tooltip_RevertMerged", "Revert this merged chapter" },
        { "Tooltip_DeleteChapter", "Delete chapter" },
        { "Tooltip_Upscale", "Upscale" },
        { "Tooltip_DeleteUpscaled", "Delete upscaled" },
        { "Dialog_DeleteUpscaledChapter_Title", "Delete Upscaled Chapter" },
        {
            "Dialog_DeleteUpscaledChapter_Content",
            "Are you sure you want to delete the upscaled version of this chapter?"
        },
        { "Header_ChapterTitle", "Chapter Title" },
        { "Header_ChapterPath", "Path" },
        { "Header_Upscaled", "Upscaled" },
        { "Header_Splits", "Splits" },
        { "Header_UpscalerProfile", "Profile" },
        { "Header_Actions", "Actions" },
        { "Status_Yes", "Yes" },
        { "Status_No", "No" },
        { "Text_NotAvailable", "N/A" },
        { "Chip_Merged", "Merged" },
        { "Chip_Pending", "Pending" },
        { "Chip_Detected", "Detected" },
        { "Chip_NoSplits", "No Splits" },
        { "Chip_Applied", "Applied" },
        { "Chip_Failed", "Failed" },
        { "Menu_ViewEdit", "View/Edit" },
        { "Menu_ApplySplits", "Apply Splits" },
        { "Suffix_Old", "(Old)" },
        // Rename progress / cancellation (RenameProgressState shared keys; Mangas, EditManga, ChapterList)
        { "Rename_Started", "Renaming to \"{0}\"..." },
        { "Rename_Preparing", "Preparing rename..." },
        { "Rename_WaitingForGate", "Waiting for the library to be free..." },
        { "Rename_Checking", "Checking chapters {0}/{1}..." },
        { "Rename_Moving", "Moving chapters {0}/{1}..." },
        { "Rename_Completed", "Finishing up..." },
        { "Rename_Cancel", "Cancel" },
        { "Rename_Cancelling", "Cancelling rename..." },
        { "Rename_Cancelled", "Rename cancelled" },
        { "Rename_Success", "Renamed to \"{0}\" in {1}s" },
        { "Rename_Merged", "A manga with this title already exists; merge queued" },
        { "ChapterRename_Started", "Renaming {0}..." },
        { "ChapterRename_File", "Renaming file {0}..." },
        { "ChapterRename_Cancelling", "Cancelling rename..." },
        { "Button_CancelRename", "Cancel" },
        { "Snackbar_RenameCancelled", "Chapter rename cancelled." },
        {
            "Snackbar_RenameRecovery_Failure",
            "The rename of {0} was cancelled, but the persisted chapter state could not be refreshed. Verify the chapter metadata before retrying."
        },
        {
            "Error_RenameStateRefresh",
            "The rename was cancelled, but the manga could not be reloaded. Reload the page before saving."
        },
        // EditManga
        { "Tooltip_Back", "Back to Mangas" },
        { "Header_EditManga", "Edit Manga" },
        { "Chip_Library", "Library: {0}" },
        { "Tab_BasicInfo", "Basic Information" },
        { "Header_BasicInfo", "Basic Information" },
        { "Label_PrimaryTitle", "Primary Title" },
        { "Helper_PrimaryTitle", "The main title of the manga" },
        { "Label_AddOldTitle", "Add old title to alternative titles" },
        { "Label_UpscalerProfile", "Upscaler Profile" },
        { "Helper_UpscalerProfile", "The upscaler profile to use for this manga" },
        { "Option_None", "None" },
        { "NotFound", "Library not found." },
        { "BackToLibraries", "Back to Libraries" },
        { "Label_ChapterMerging", "Chapter Merging" },
        { "Helper_ChapterMerging", "Whether to merge chapter parts" },
        { "Option_Default", "Default" },
        { "Option_AlwaysMerge", "Always Merge" },
        { "Option_NeverMerge", "Never Merge" },
        { "Warning_Experimental", "Warning: This feature is experimental" },
        { "Label_Created", "Created:" },
        { "Label_Modified", "Modified:" },
        { "Tab_AltTitles", "Alternative Titles" },
        { "Header_AltTitles", "Alternative Titles" },
        { "Header_AddNewTitle", "Add New Title" },
        { "Label_AltTitle", "Alternative Title" },
        { "Helper_AltTitle", "Enter an alternative title" },
        { "Button_AddTitle", "Add Title" },
        { "Header_CurrentTitles", "Current Alternative Titles" },
        { "Text_NoTitles", "No alternative titles added yet." },
        { "Tooltip_RemoveTitle", "Remove this title" },
        { "Tab_Chapters", "Chapters" },
        { "Header_ChapterManagement", "Chapter Management" },
        { "Text_UnsavedChanges", "You have unsaved changes." },
        { "Text_NoChanges", "No changes made." },
        { "Button_Cancel", "Cancel" },
        { "Button_SaveChanges", "Save Changes" },
        { "Error_FormValidation", "Please fix the errors in the form." },
        { "Error_ChangeTitle", "Failed to change manga title." },
        { "Success_Update", "Manga updated successfully." },
        { "Error_Saving", "Error saving manga {0}" },
        { "Loading", "Loading..." },
        // Mangas
        { "LibraryToBrowse", "Library to browse" },
        { "Library_All", "All" },
        { "SearchLabel", "Search" },
        { "SearchPlaceholder", "Search for mangas..." },
        { "Header_Library", "Library" },
        { "Header_Title", "Title" },
        { "Header_Chapters", "Chapters" },
        { "Header_ShouldUpscale", "Should Upscale" },
        { "ChapterCount", "{0} ({1} upscaled)" },
        { "Word_Chapter", "chapter" },
        { "UseLibrarySettings", "Use Library Settings" },
        { "Tooltip_Edit", "Edit this manga" },
    };

    public LocalizedString this[string name]
    {
        get
        {
            // Handle context-specific keys
            if (typeof(T).Name.Contains("TaskQueues"))
            {
                if (name == "Title")
                    return new LocalizedString(name, "Currently running tasks");
                if (name == "CancelPending_NotPending")
                {
                    return new LocalizedString(
                        name,
                        "The task is no longer pending; it may have started or already finished"
                    );
                }
            }
            if (typeof(T).Name.Contains("DeleteMangasDialog"))
            {
                switch (name)
                {
                    case "Title_Single":
                        return new LocalizedString(name, "Delete manga '{0}'?");
                    case "Title_Multiple":
                        return new LocalizedString(name, "Delete {0} mangas?");
                    case "Option_Original":
                        return new LocalizedString(name, "Delete original files");
                    case "Option_Upscaled":
                        return new LocalizedString(name, "Delete upscaled files");
                    case "Button_Delete":
                        return new LocalizedString(name, "Delete");
                    case "Queued_Single":
                        return new LocalizedString(
                            name,
                            "Added the deletion of manga '{0}' to the task queue."
                        );
                    case "Queued_Multiple":
                        return new LocalizedString(
                            name,
                            "Added the deletion of {0} mangas to the task queue."
                        );
                    case "Error_Queuing":
                        return new LocalizedString(
                            name,
                            "Error: the deletion could not be queued: {0}"
                        );
                }
            }
            if (typeof(T).Name.Contains("MergeMangaDialog"))
            {
                switch (name)
                {
                    case "Title_Single":
                        return new LocalizedString(name, "Merge manga '{0}'?");
                    case "Title_Multiple":
                        return new LocalizedString(name, "Merge {0} mangas?");
                    case "SelectPrimary":
                        return new LocalizedString(name, "Select primary manga");
                    case "Button_Merge":
                        return new LocalizedString(name, "Merge");
                    case "Queued_Single":
                        return new LocalizedString(
                            name,
                            "Added the merge into '{0}' to the task queue."
                        );
                    case "Queued_Multiple":
                        return new LocalizedString(
                            name,
                            "Added the merge of {0} mangas into '{1}' to the task queue."
                        );
                    case "Error_Queuing":
                        return new LocalizedString(
                            name,
                            "Error: the merge could not be queued: {0}"
                        );
                }
            }
            if (typeof(T).Name.Contains("EditLibraryRenames"))
            {
                if (name == "Title")
                    return new LocalizedString(name, "Edit Rename Rules");
                if (name == "Description")
                    return new LocalizedString(
                        name,
                        "Define regex or substring replacements to apply during ingest."
                    );
            }
            if (typeof(T).Name.Contains("EditLibraryFilters") && name == "Title")
            {
                return new LocalizedString(name, "Edit Ingest Filters");
            }

            if (_translations.TryGetValue(name, out var value))
            {
                return new LocalizedString(name, value);
            }
            // Fallback: return the key itself if not found, or a default format
            return new LocalizedString(name, name);
        }
    }

    public LocalizedString this[string name, params object[] arguments] =>
        new LocalizedString(name, string.Format(this[name].Value, arguments));

    public IEnumerable<LocalizedString> GetAllStrings(bool includeParentCultures) =>
        Enumerable.Empty<LocalizedString>();
}
