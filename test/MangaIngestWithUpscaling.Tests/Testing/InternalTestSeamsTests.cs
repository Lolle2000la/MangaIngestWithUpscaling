using MangaIngestWithUpscaling.Helpers;
using MangaIngestWithUpscaling.Testing;

namespace MangaIngestWithUpscaling.Tests.Testing;

public class InternalTestSeamsTests
{
    [Fact]
    [Trait("Category", "Unit")]
    public void Seams_DefaultToNull()
    {
        Assert.Null(InternalTestSeams.BeforeDirectoryDelete);
        Assert.Null(InternalTestSeams.MutationProbeLog);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task Seams_AreIsolatedPerAsyncFlowAndRestoreToTheParentFlow()
    {
        Assert.Null(InternalTestSeams.BeforeDirectoryDelete);

        Action<string>? parentHook = _ => { };
        InternalTestSeams.BeforeDirectoryDelete = parentHook;
        try
        {
            Action<string>? inherited = await Task.Run(async () =>
            {
                Action<string>? inheritedHook = InternalTestSeams.BeforeDirectoryDelete;
                InternalTestSeams.BeforeDirectoryDelete = null;
                await Task.Yield();
                Assert.Null(InternalTestSeams.BeforeDirectoryDelete);
                return inheritedHook;
            });

            Assert.Same(parentHook, inherited);
            Assert.Same(parentHook, InternalTestSeams.BeforeDirectoryDelete);
        }
        finally
        {
            InternalTestSeams.BeforeDirectoryDelete = null;
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void CreateUnversionedOriginalArchiveIndex_ProducesSnapshotRefusedAsUnversioned()
    {
        string path = Path.Combine(Path.GetTempPath(), "unversioned-seam-test", "Ch1.cbz");
        OriginalArchiveIndex index = InternalTestSeams.CreateUnversionedOriginalArchiveIndex([
            new OriginalArchiveEntry(1, path),
        ]);

        Assert.Equal(
            OriginalArchiveIndex.UnversionedSnapshotReason,
            index.GetMutationStaleReason()
        );
    }
}
