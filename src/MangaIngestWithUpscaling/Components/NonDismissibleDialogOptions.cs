using MudBlazor;

namespace MangaIngestWithUpscaling.Components;

/// <summary>
///     Shared dialog options for dialogs that mutate data while their Submit is in flight.
/// </summary>
/// <remarks>
///     Backdrop clicks, Escape, navigation and the header close button must not dismiss such a
///     dialog while its mutation runs, or the parent could skip its reload/success path and clear
///     its busy guard while the write is still in flight. Callers that pass layout options should
///     derive theirs from <see cref="Create" /> so the non-dismissible flags are never dropped.
/// </remarks>
public static class NonDismissibleDialogOptions
{
    /// <summary>
    ///     Shared instance for component-level <c>&lt;MudDialog Options="..."&gt;</c> defaults.
    ///     <see cref="DialogOptions" /> is an immutable record with init-only properties, so the
    ///     instance can be reused across renders.
    /// </summary>
    public static DialogOptions Default { get; } =
        new()
        {
            BackdropClick = false,
            CloseOnEscapeKey = false,
            CloseOnNavigation = false,
            CloseButton = false,
        };

    /// <summary>
    ///     Creates a fresh options instance for dialog calls that may be combined with caller
    ///     layout options via a <c>with</c> expression.
    /// </summary>
    public static DialogOptions Create() => Default with { };
}
