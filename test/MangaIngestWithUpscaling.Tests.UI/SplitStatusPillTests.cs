using System;
using MangaIngestWithUpscaling.Components.MangaManagement.Chapters;
using MangaIngestWithUpscaling.Data.Analysis;
using Microsoft.Extensions.Localization;
using MudBlazor.Services;

namespace MangaIngestWithUpscaling.Tests.UI;

public class SplitStatusPillTests : BunitContext
{
    public SplitStatusPillTests()
    {
        Services.AddMudServices();
        Services.AddSingleton(typeof(IStringLocalizer<>), typeof(MockStringLocalizer<>));

        JSInterop.Mode = JSRuntimeMode.Loose;
        JSInterop.SetupVoid("mudPopover.initialize").SetVoidResult();
        JSInterop.SetupVoid("mudKeyInterceptor.connect").SetVoidResult();
        JSInterop.SetupVoid("mudKeyInterceptor.updatekey").SetVoidResult();
        JSInterop.SetupVoid("mudScrollManager.lockScroll").SetVoidResult();
        JSInterop.SetupVoid("mudScrollListener.listenForScroll").SetVoidResult();
    }

    [Fact]
    public void Render_WhenDetectionFailed_ShowsTheRecordedFailureReason()
    {
        // The recorded reason is the only thing that tells a user why a chapter will not be re-detected;
        // without it the Failed chip is indistinguishable from a silent endless loop.
        var cut = Render<SplitStatusPill>(parameters =>
            parameters
                .Add(p => p.Status, SplitProcessingStatus.Failed)
                .Add(p => p.FailureReason, "001.jpg: Input buffer is smaller than requested bytes")
        );

        Assert.Contains(
            "001.jpg: Input buffer is smaller than requested bytes",
            cut.Markup,
            StringComparison.Ordinal
        );
    }

    [Fact]
    public void Render_WhenFailureReasonIsUnset_ShowsNoReasonText()
    {
        var cut = Render<SplitStatusPill>(parameters =>
            parameters.Add(p => p.Status, SplitProcessingStatus.Failed)
        );

        Assert.Empty(cut.FindAll("span.mud-typography-caption"));
    }

    [Fact]
    public void Render_WhenFailureReasonIsLong_ShortensItForTheTableCell()
    {
        var reason = new string('x', 400);

        var cut = Render<SplitStatusPill>(parameters =>
            parameters
                .Add(p => p.Status, SplitProcessingStatus.Failed)
                .Add(p => p.FailureReason, reason)
        );

        Assert.DoesNotContain(reason, cut.Markup, StringComparison.Ordinal);

        var caption = cut.Find("span.mud-typography-caption").TextContent;
        Assert.EndsWith("…", caption, StringComparison.Ordinal);
        Assert.Equal(161, caption.Length);
    }
}
