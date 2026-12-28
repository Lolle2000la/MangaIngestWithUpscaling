using System.ComponentModel.DataAnnotations;
using System.Reflection;
using MangaIngestWithUpscaling.Shared.Data.LibraryManagement;
using MangaIngestWithUpscaling.Shared.Services.Upscaling;

namespace MangaIngestWithUpscaling.Shared.Tests.Data.LibraryManagement;

public class EnumTests
{
    [Theory]
    [InlineData(ScaleFactor.OneX, 1)]
    [InlineData(ScaleFactor.TwoX, 2)]
    [InlineData(ScaleFactor.ThreeX, 3)]
    [InlineData(ScaleFactor.FourX, 4)]
    [Trait("Category", "Unit")]
    public void ScaleFactor_EnumValues_ShouldHaveCorrectIntegerValues(
        ScaleFactor scaleFactor,
        int expectedValue
    )
    {
        // Act & Assert
        Assert.Equal(expectedValue, (int)scaleFactor);
    }

    [Theory]
    [InlineData(ScaleFactor.OneX, "1x")]
    [InlineData(ScaleFactor.TwoX, "2x")]
    [InlineData(ScaleFactor.ThreeX, "3x")]
    [InlineData(ScaleFactor.FourX, "4x")]
    [Trait("Category", "Unit")]
    public void ScaleFactor_DisplayNames_ShouldBeCorrect(
        ScaleFactor scaleFactor,
        string expectedDisplayName
    )
    {
        // Arrange
        var field = scaleFactor.GetType().GetField(scaleFactor.ToString());
        var displayAttribute = field?.GetCustomAttribute<DisplayAttribute>();

        // Act & Assert
        Assert.NotNull(displayAttribute);
        Assert.Equal(expectedDisplayName, displayAttribute.Name);
    }

    [Theory]
    [InlineData(CompressionFormat.Avif, "AVIF")]
    [InlineData(CompressionFormat.Png, "PNG")]
    [InlineData(CompressionFormat.Webp, "WebP")]
    [InlineData(CompressionFormat.Jpg, "JPEG")]
    [Trait("Category", "Unit")]
    public void CompressionFormat_DisplayNames_ShouldBeCorrect(
        CompressionFormat format,
        string expectedDisplayName
    )
    {
        // Arrange
        var field = format.GetType().GetField(format.ToString());
        var displayAttribute = field?.GetCustomAttribute<DisplayAttribute>();

        // Act & Assert
        Assert.NotNull(displayAttribute);
        Assert.Equal(expectedDisplayName, displayAttribute.Name);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void ScaleFactor_Unknown_IsZeroAndValuesHaveNoDuplicates()
    {
        Assert.Equal(0, (int)ScaleFactor.Unknown);
        ScaleFactor[] values = Enum.GetValues<ScaleFactor>();
        Assert.Equal(5, values.Length);
        Assert.Equal(values.Length, values.Select(value => (int)value).Distinct().Count());
        Assert.Equal(1, (int)ScaleFactor.OneX);
        Assert.Equal(2, (int)ScaleFactor.TwoX);
        Assert.Equal(3, (int)ScaleFactor.ThreeX);
        Assert.Equal(4, (int)ScaleFactor.FourX);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void UpscaleExecutionSide_ExplicitValues_AreFrozen()
    {
        Assert.Equal(0, (int)UpscaleExecutionSide.Unknown);
        Assert.Equal(1, (int)UpscaleExecutionSide.Server);
        Assert.Equal(2, (int)UpscaleExecutionSide.Worker);
        Assert.Equal(3, Enum.GetValues<UpscaleExecutionSide>().Length);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void UpscalerMethodAndCompressionFormat_ValuesUnchanged()
    {
        // The legacy marker stores these numerically; adding a zero member elsewhere must not move
        // them.
        Assert.Equal(0, (int)UpscalerMethod.MangaJaNai);
        Assert.Single(Enum.GetValues<UpscalerMethod>());
        Assert.Equal(0, (int)CompressionFormat.Avif);
        Assert.Equal(1, (int)CompressionFormat.Png);
        Assert.Equal(2, (int)CompressionFormat.Webp);
        Assert.Equal(3, (int)CompressionFormat.Jpg);
        Assert.Equal(4, Enum.GetValues<CompressionFormat>().Length);
    }
}
