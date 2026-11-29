using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using MangaIngestWithUpscaling.Data.LibraryManagement;

namespace MangaIngestWithUpscaling.Data.Analysis;

public enum SplitProcessingStatus
{
    Pending = 0,
    Detected = 1,
    Applied = 2,
    Failed = 3,
    Processing = 4,
    NoSplitsFound = 5,
}

public class ChapterSplitProcessingState
{
    /// <summary>
    /// Upper bound for <see cref="FailureMessage"/>. Detection collects one error per page, so a whole
    /// chapter's worth of messages is unbounded; the row only has to say enough for a human to act on.
    /// </summary>
    public const int MaxFailureMessageLength = 500;

    public int Id { get; set; }

    public int ChapterId { get; set; }

    [ForeignKey(nameof(ChapterId))]
    public Chapter Chapter { get; set; } = null!;

    /// <summary>
    /// The detector version that was last successfully run on this chapter.
    /// </summary>
    public int LastProcessedDetectorVersion { get; set; }

    /// <summary>
    /// The detector version whose splits were last applied to this chapter.
    /// </summary>
    public int LastAppliedDetectorVersion { get; set; }

    public SplitProcessingStatus Status { get; set; }

    /// <summary>
    /// The detector version whose run failed on this chapter, or <c>null</c> when the last run did not
    /// fail. Unlike <see cref="LastProcessedDetectorVersion"/> this records a terminal outcome, so the
    /// integrity sweep can stop re-running the same undecodable chapter: a failure at the current
    /// detector version and on the same file suppresses automatic re-detection until the version
    /// advances, the file is replaced, or a human retries.
    /// <para>
    /// Accepted limitation: this marker is keyed on the detector version constant, not on the detector
    /// model file. Replacing the model without bumping
    /// <c>SplitDetectionService.CURRENT_DETECTOR_VERSION</c> leaves chapters that failed against the old
    /// model suppressed until someone retries them by hand.
    /// </para>
    /// </summary>
    public int? FailedDetectorVersion { get; set; }

    /// <summary>
    /// Why the run recorded in <see cref="FailedDetectorVersion"/> failed, truncated to
    /// <see cref="MaxFailureMessageLength"/> characters. Lets the UI explain the failure (e.g. an
    /// archive whose pages cannot be decoded) instead of looping silently.
    /// </summary>
    [MaxLength(MaxFailureMessageLength)]
    public string? FailureMessage { get; set; }

    /// <summary>
    /// Length of the chapter file that failed, paired with <see cref="FailedFileLastWriteUtcTicks"/>.
    /// The failure verdict belongs to those bytes: re-downloading a repaired chapter overwrites the file,
    /// and the sweep has to see that and re-run instead of honouring a decision about a file that no
    /// longer exists.
    /// </summary>
    public long? FailedFileLength { get; set; }

    /// <summary>
    /// Last-write time of the chapter file that failed, in UTC ticks. See
    /// <see cref="FailedFileLength"/>; the pair mirrors the signature
    /// <c>SplitDetectionService</c> keys its in-process failure cache on.
    /// </summary>
    public long? FailedFileLastWriteUtcTicks { get; set; }

    /// <summary>
    /// The recorded file signature, or <c>null</c> when it was not captured (a row written before the
    /// signature existed, or a chapter file whose metadata could not be read). A <c>null</c> signature
    /// never suppresses anything.
    /// </summary>
    [NotMapped]
    public ChapterFileSignature? FailedFileSignature =>
        FailedFileLength is { } length && FailedFileLastWriteUtcTicks is { } ticks
            ? new ChapterFileSignature(length, ticks)
            : null;

    public DateTime ModifiedAt { get; set; } = DateTime.UtcNow;
}
