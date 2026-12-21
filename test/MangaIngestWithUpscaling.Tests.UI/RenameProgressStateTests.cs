using System;
using System.Threading;
using System.Threading.Tasks;
using MangaIngestWithUpscaling.Components.MangaManagement;

namespace MangaIngestWithUpscaling.Tests.UI;

/// <summary>
///     Unit tests for the rename lifecycle shared by <see cref="Mangas" /> and <see cref="EditManga" />,
///     focused on the cancel race: the components await a render between <c>BeginRename</c> and
///     <c>BeginCancellation</c>, and a Cancel click landing in that window must not hand the
///     metadata changer an uncancelled token.
/// </summary>
public class RenameProgressStateTests
{
    private static RenameProgressState CreateState() =>
        new(new MockStringLocalizer<RenameProgressState>(), () => Task.CompletedTask);

    [Fact]
    public void CancelRename_BeforeBeginCancellation_ReturnsAlreadyCanceledToken()
    {
        var state = CreateState();
        state.BeginRename("Renaming to \"New Title\"...");

        // The user clicks Cancel while the component is still awaiting its first render, before
        // BeginCancellation has run; the click must signal the real token source, not no-op.
        state.CancelRename();
        Assert.True(state.IsCancelling);
        Assert.Contains("Cancelling", state.Status, StringComparison.Ordinal);
        Assert.True(state.Cancellation!.IsCancellationRequested);

        var token = state.BeginCancellation();
        Assert.True(token.IsCancellationRequested);

        var source = state.Cancellation;
        state.EndRename();
        Assert.False(state.IsRenaming);
        Assert.False(state.IsCancelling);
        Assert.Null(state.Progress);
        Assert.Equal(string.Empty, state.Status);
        Assert.Null(state.Cancellation);
        Assert.Throws<ObjectDisposedException>(() =>
        {
            _ = source!.Token;
        });
    }

    [Fact]
    public void BeginCancellation_WithoutCancel_IsNotCanceled_ThenCancelCancelsToken()
    {
        var state = CreateState();
        state.BeginRename("Renaming to \"New Title\"...");

        var token = state.BeginCancellation();
        Assert.False(token.IsCancellationRequested);
        Assert.False(state.IsCancelling);

        state.CancelRename();
        Assert.True(token.IsCancellationRequested);
        Assert.True(state.IsCancelling);
        Assert.Contains("Cancelling", state.Status, StringComparison.Ordinal);

        state.EndRename();
        Assert.False(state.IsRenaming);
        Assert.False(state.IsCancelling);
        Assert.Null(state.Cancellation);
    }

    [Fact]
    public void RenameCancellationState_CancelBeforeBegin_HandsOutAlreadyCanceledToken()
    {
        var state = new RenameCancellationState();

        // The cancel lands before the token source exists: the request must be remembered and
        // honored by the next Begin instead of being lost.
        state.Cancel();
        Assert.True(state.IsCancelRequested);

        CancellationToken token = state.Begin();
        Assert.True(token.IsCancellationRequested);

        state.Reset();
        Assert.False(state.IsCancelRequested);

        // After a reset the next operation starts uncanceled.
        CancellationToken next = state.Begin();
        Assert.False(next.IsCancellationRequested);
    }

    [Fact]
    public void RenameCancellationState_CancelAfterBegin_CancelsHandedOutToken()
    {
        var state = new RenameCancellationState();
        CancellationToken token = state.Begin();
        Assert.False(token.IsCancellationRequested);
        Assert.False(state.IsCancelRequested);

        state.Cancel();
        Assert.True(state.IsCancelRequested);
        Assert.True(token.IsCancellationRequested);

        state.Reset();
        Assert.False(state.IsCancelRequested);

        // After a reset the next operation starts uncanceled.
        CancellationToken next = state.Begin();
        Assert.False(next.IsCancellationRequested);
    }
}
