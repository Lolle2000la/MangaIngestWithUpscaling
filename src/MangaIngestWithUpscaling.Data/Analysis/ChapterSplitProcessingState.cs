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
    /// Upper bound for <see cref="FailureMessage"/>: a per-page error dump is unbounded, and the row only
    /// has to say enough for a human to act on.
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
    /// The detector version whose run failed, or <c>null</c> if the last run did not fail. Compared with
    /// equality to <c>CURRENT_DETECTOR_VERSION</c>, so bumping the version re-runs the chapter.
    /// </summary>
    /// <remarks>
    /// Keyed on the version constant, not the model file: swapping the model without bumping the constant
    /// keeps chapters that failed against the old one suppressed until someone retries them.
    /// </remarks>
    public int? FailedDetectorVersion { get; set; }

    /// <summary>
    /// Why the run recorded in <see cref="FailedDetectorVersion"/> failed, truncated to
    /// <see cref="MaxFailureMessageLength"/> and shown in the UI.
    /// </summary>
    [MaxLength(MaxFailureMessageLength)]
    public string? FailureMessage { get; set; }

    /// <summary>
    /// Length of the chapter file the failure was recorded against. Suppression is scoped to these bytes,
    /// so a re-downloaded archive re-arms detection.
    /// </summary>
    public long? FailedFileLength { get; set; }

    /// <summary>
    /// Last-write time of that file in UTC ticks. See <see cref="FailedFileLength"/>.
    /// </summary>
    public long? FailedFileLastWriteUtcTicks { get; set; }

    /// <summary>
    /// The recorded signature as a value, or <c>null</c> when it was never captured. A <c>null</c>
    /// signature suppresses nothing.
    /// </summary>
    [NotMapped]
    public ChapterFileSignature? FailedFileSignature =>
        FailedFileLength is { } length && FailedFileLastWriteUtcTicks is { } ticks
            ? new ChapterFileSignature(length, ticks)
            : null;

    public DateTime ModifiedAt { get; set; } = DateTime.UtcNow;
}
