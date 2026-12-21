using MangaIngestWithUpscaling.Services.MetadataHandling;
using Microsoft.Extensions.Localization;

namespace MangaIngestWithUpscaling.Components.MangaManagement;

/// <summary>
///     Owns the inline manga-rename progress state shared by the manga list (<see cref="Mangas" />)
///     and the edit form (<see cref="EditManga" />): the progress snapshot, the localized status
///     line, the cancelling flag and token source, the progress percentage, the coalesced render
///     scheduling and the cancel action. Both surfaces report the same <see cref="MangaRenameProgress" />
///     phases, so the formatting and lifecycle live here instead of being duplicated per page.
/// </summary>
public sealed class RenameProgressState
{
    private readonly IStringLocalizer<RenameProgressState> _loc;
    private readonly Func<Task> _refreshAsync;
    private int _refreshPending;

    public RenameProgressState(IStringLocalizer<RenameProgressState> loc, Func<Task> refreshAsync)
    {
        _loc = loc;
        _refreshAsync = refreshAsync;
    }

    /// <summary>Whether a rename is currently in flight; drives the progress panel and disables the surfaces.</summary>
    public bool IsRenaming { get; private set; }

    /// <summary>Whether the user has requested cancellation of the in-flight rename.</summary>
    public bool IsCancelling { get; private set; }

    /// <summary>The status line shown next to the progress bar.</summary>
    public string Status { get; private set; } = string.Empty;

    /// <summary>The most recent progress report, or null until the first one arrives.</summary>
    public MangaRenameProgress? Progress { get; private set; }

    /// <summary>The token source handed to the metadata changer while a rename is in flight.</summary>
    public CancellationTokenSource? Cancellation { get; private set; }

    /// <summary>
    ///     Completion percentage of the current phase set, or null while indeterminate (no report yet
    ///     or unknown total); the progress bar renders as indeterminate in that case.
    /// </summary>
    public double? Percent =>
        Progress is { Total: > 0 } p
            ? Math.Clamp((p.Current ?? 0) * 100.0 / p.Total.Value, 0, 100)
            : null;

    /// <summary>Creates the progress reporter to hand to the metadata changer.</summary>
    public IProgress<MangaRenameProgress> CreateProgress() =>
        new InlineProgress<MangaRenameProgress>(Report);

    /// <summary>Marks a rename as started with its initial status line.</summary>
    public void BeginRename(string status)
    {
        IsRenaming = true;
        IsCancelling = false;
        Progress = null;
        Status = status;
        // Create the token source synchronously: the cancel button renders during the await that
        // follows BeginRename, and a cancel click landing in that window must signal a real token
        // instead of finding nothing to cancel.
        Cancellation?.Dispose();
        Cancellation = new CancellationTokenSource();
    }

    /// <summary>
    ///     Returns the token to hand to the metadata changer. The source is normally created by
    ///     <see cref="BeginRename" />; if cancellation was already requested before this call (the
    ///     user clicked Cancel during the pre-render await) the returned token is already cancelled,
    ///     so the changer never starts an uncancellable rename.
    /// </summary>
    public CancellationToken BeginCancellation()
    {
        Cancellation ??= new CancellationTokenSource();
        if (IsCancelling)
        {
            try
            {
                Cancellation.Cancel();
            }
            catch (ObjectDisposedException) { }
        }

        return Cancellation.Token;
    }

    /// <summary>
    ///     Requests cancellation of the in-flight rename: flips the cancelling flag, shows the
    ///     cancelling status and signals the changer's token. No-op when no rename is running.
    /// </summary>
    public void CancelRename()
    {
        if (!IsRenaming)
        {
            return;
        }

        IsCancelling = true;
        Status = _loc["Rename_Cancelling"];
        try
        {
            Cancellation?.Cancel();
        }
        catch (ObjectDisposedException) { }
        ScheduleRefresh();
    }

    /// <summary>
    ///     Clears all rename state and disposes the token source; call from the changer's finally
    ///     block before the final render.
    /// </summary>
    public void EndRename()
    {
        IsRenaming = false;
        IsCancelling = false;
        Progress = null;
        Status = string.Empty;
        Cancellation?.Dispose();
        Cancellation = null;
        Interlocked.Exchange(ref _refreshPending, 0);
    }

    private void Report(MangaRenameProgress progress)
    {
        Progress = progress;
        Status = FormatStatus(progress);
        ScheduleRefresh();
    }

    private string FormatStatus(MangaRenameProgress progress)
    {
        var status = progress.Phase switch
        {
            RenamePhase.Preparing => _loc["Rename_Preparing"],
            RenamePhase.WaitingForGate => _loc["Rename_WaitingForGate"],
            RenamePhase.Checking => string.Format(
                _loc["Rename_Checking"],
                progress.Current,
                progress.Total
            ),
            RenamePhase.Moving => string.Format(
                _loc["Rename_Moving"],
                progress.Current,
                progress.Total
            ),
            RenamePhase.Completed => _loc["Rename_Completed"],
            _ => _loc["Rename_Completed"],
        };
        if (!string.IsNullOrWhiteSpace(progress.StatusMessage))
        {
            status = $"{status} ({progress.StatusMessage})";
        }

        return status;
    }

    // Coalesce progress updates so a large series does not trigger one render per chapter; at most
    // one StateHasChanged is queued at a time and it reads the latest fields.
    private void ScheduleRefresh()
    {
        if (Interlocked.Exchange(ref _refreshPending, 1) == 1)
        {
            return;
        }

        // Fire-and-forget: RefreshAndResetAsync never throws synchronously, and the reset in its
        // finally runs whether the queued render completed or faulted (the component may have been
        // disposed mid-rename).
        _ = RefreshAndResetAsync();
    }

    private async Task RefreshAndResetAsync()
    {
        try
        {
            await _refreshAsync();
        }
        finally
        {
            Interlocked.Exchange(ref _refreshPending, 0);
        }
    }
}

/// <summary>Adapts a callback to <see cref="IProgress{T}" /> for the metadata changer's progress reports.</summary>
public sealed class InlineProgress<T>(Action<T> handler) : IProgress<T>
{
    public void Report(T value) => handler(value);
}

/// <summary>
///     Owns the <see cref="CancellationTokenSource" /> for one inline-rename operation so a cancel
///     request can never be lost to the create-token-source-after-render ordering: <see cref="Begin" />
///     creates the source synchronously and hands out an already-cancelled token when <see cref="Cancel" />
///     was requested before or during the begin, and <see cref="Cancel" /> signals the source whether
///     or not a token has been handed out yet. Used by the ChapterList inline chapter rename; the
///     page-level rename surfaces use <see cref="RenameProgressState" /> instead.
/// </summary>
public sealed class RenameCancellationState
{
    private CancellationTokenSource? _cts;
    private bool _cancelRequested;

    /// <summary>Whether <see cref="Cancel" /> has been requested for the current operation.</summary>
    public bool IsCancelRequested => _cancelRequested;

    /// <summary>
    ///     Creates the token source for a new operation and returns its token. When cancellation was
    ///     already requested, the returned token is already cancelled so the caller never starts an
    ///     uncancellable operation. Call <see cref="Reset" /> first to start a fresh operation.
    /// </summary>
    public CancellationToken Begin()
    {
        _cts?.Dispose();
        _cts = new CancellationTokenSource();
        if (_cancelRequested)
        {
            try
            {
                _cts.Cancel();
            }
            catch (ObjectDisposedException) { }
        }

        return _cts.Token;
    }

    /// <summary>
    ///     Requests cancellation of the current operation: remembers the request and signals the
    ///     token source when one exists. Safe to call whether or not <see cref="Begin" /> has run.
    /// </summary>
    public void Cancel()
    {
        _cancelRequested = true;
        if (_cts is null)
        {
            return;
        }

        try
        {
            _cts.Cancel();
        }
        catch (ObjectDisposedException) { }
    }

    /// <summary>
    ///     Clears the request flag and disposes the token source; call before the next <see cref="Begin" />
    ///     and from the rename's finally block.
    /// </summary>
    public void Reset()
    {
        _cancelRequested = false;
        _cts?.Dispose();
        _cts = null;
    }
}
