using MangaIngestWithUpscaling.Components.Upscaling;
using MangaIngestWithUpscaling.Shared.Data.LibraryManagement;

namespace MangaIngestWithUpscaling.Tests.Components.Upscaling;

/// <summary>
///     Pins the shared scale-factor selectability rule directly, so removing an explicit guard
///     from the form or a save path cannot go unnoticed: the UI validation tests alone stop
///     earlier (form validation) and would keep passing against a guard-free implementation.
/// </summary>
public class UpscalerProfileValidationTests
{
    [Theory]
    [InlineData(ScaleFactor.Unknown)]
    [InlineData((ScaleFactor)5)]
    [InlineData((ScaleFactor)int.MinValue)]
    public void IsSelectableScalingFactor_RejectsUnknownAndUndefinedEnumNumbers(ScaleFactor factor)
    {
        // Unknown has no display resource and markers written with it would fail the marker's
        // own strict root validation (scalingFactor >= 1); undefined enum numbers are not
        // selectable either.
        Assert.False(UpscalerProfileValidation.IsSelectableScalingFactor(factor));
    }

    [Theory]
    [InlineData(ScaleFactor.OneX)]
    [InlineData(ScaleFactor.TwoX)]
    [InlineData(ScaleFactor.ThreeX)]
    [InlineData(ScaleFactor.FourX)]
    public void IsSelectableScalingFactor_AcceptsEveryDefinedProfileScaleFactor(ScaleFactor factor)
    {
        Assert.True(UpscalerProfileValidation.IsSelectableScalingFactor(factor));
    }
}
