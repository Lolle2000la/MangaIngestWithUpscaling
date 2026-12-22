using MangaIngestWithUpscaling.Shared.Services.ImageProcessing;
using MangaIngestWithUpscaling.Shared.Services.Upscaling.Spool;

namespace MangaIngestWithUpscaling.Shared.Tests.Services.Upscaling.Spool;

public class PagePlanBuilderTests
{
    private static readonly PagePlanContext Context = new(
        Scale: 2,
        Format: ".png",
        IsFp16: true,
        Backend: "CPU"
    );

    [Fact]
    public void BuildEntry_ConfidentGrayscaleMetadata_UsesEveryContextField()
    {
        PageImageMetadata metadata = new(120, 340, IsGrayscale: true, HasConfidence: true);

        PagePlanEntry entry = PagePlanBuilder.BuildEntry(5, metadata, Context);

        Assert.Equal(5, entry.PageIndex);
        Assert.False(entry.LowConfidence);
        Assert.Equal(
            new PagePlanKey(
                ModelHint: null,
                Width: 120,
                Height: 340,
                Scale: 2,
                IsGrayscale: true,
                Format: ".png",
                IsFp16: true,
                Backend: "CPU"
            ),
            entry.Key
        );
    }

    [Fact]
    public void BuildEntry_PreprocessedAndImageMetadata_ProduceTheSameEntry()
    {
        PageImageMetadata metadata = new(80, 90, IsGrayscale: false, HasConfidence: true);
        PreprocessedPageMetadata preprocessed = new("page.png", 80, 90, false, true);

        Assert.Equal(
            PagePlanBuilder.BuildEntry(1, metadata, Context),
            PagePlanBuilder.BuildEntry(1, preprocessed, Context)
        );
    }

    [Theory]
    [InlineData(false, true, 10, 10)]
    [InlineData(true, false, 10, 10)]
    [InlineData(true, true, 0, 10)]
    [InlineData(true, true, 10, 0)]
    public void BuildEntry_UntrustworthyOrUnknownMetadata_IsLowConfidence(
        bool isGrayscaleKnown,
        bool hasConfidence,
        int width,
        int height
    )
    {
        PageImageMetadata metadata = new(
            width,
            height,
            IsGrayscale: isGrayscaleKnown ? true : null,
            HasConfidence: hasConfidence
        );

        PagePlanEntry entry = PagePlanBuilder.BuildEntry(0, metadata, Context);

        Assert.True(entry.LowConfidence);
        Assert.Null(entry.Key.ModelHint);
    }

    [Fact]
    public void BuildEntry_NullMetadata_IsLowConfidenceWithZeroShape()
    {
        PagePlanEntry entry = PagePlanBuilder.BuildEntry(3, (PageImageMetadata?)null, Context);

        Assert.True(entry.LowConfidence);
        Assert.Equal(0, entry.Key.Width);
        Assert.Equal(0, entry.Key.Height);
        Assert.Null(entry.Key.IsGrayscale);
        Assert.Null(entry.Key.ModelHint);
    }

    [Fact]
    public void BuildEntry_UsesProvisionalHintOnlyForConfidentMetadata()
    {
        string modelsDirectory = Path.Combine(
            Directory.CreateTempSubdirectory("plan_hint").FullName,
            "models"
        );
        Directory.CreateDirectory(modelsDirectory);
        try
        {
            File.WriteAllBytes(
                Path.Combine(modelsDirectory, "2x_MangaJaNai_1200p_v1.onnx"),
                [1, 2, 3]
            );
            var context = Context with
            {
                ModelHints = ProvisionalModelHintResolver.Create(
                    modelsDirectory,
                    scale: 2,
                    useFp16: true,
                    preferredModelArchitectures: null
                ),
            };

            PagePlanEntry confident = PagePlanBuilder.BuildEntry(
                0,
                new PageImageMetadata(120, 1000, true, true),
                context
            );
            PagePlanEntry lowConfidence = PagePlanBuilder.BuildEntry(
                1,
                new PageImageMetadata(120, 1000, true, false),
                context
            );

            Assert.Equal("2x_MangaJaNai_1200p_v1.onnx", confident.Key.ModelHint);
            Assert.Null(lowConfidence.Key.ModelHint);
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(modelsDirectory)!, recursive: true);
        }
    }

    [Fact]
    public void ProvisionalModelHintResolver_MissingModelsDirectory_DegradesToNullHint()
    {
        ProvisionalModelHintResolver resolver = ProvisionalModelHintResolver.Create(
            Path.Combine(Path.GetTempPath(), $"missing-models-{Guid.NewGuid():N}"),
            scale: 2,
            useFp16: true,
            preferredModelArchitectures: null
        );

        Assert.Null(resolver.Resolve(isGrayscale: true, height: 1000));
    }
}
