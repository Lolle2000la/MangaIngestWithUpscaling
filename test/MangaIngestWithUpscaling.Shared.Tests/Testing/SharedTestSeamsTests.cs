using MangaIngestWithUpscaling.Shared.Testing;

namespace MangaIngestWithUpscaling.Shared.Tests.Testing;

public class SharedTestSeamsTests
{
    [Fact]
    [Trait("Category", "Unit")]
    public void ScratchDirectoryObserver_DefaultsToNull()
    {
        Assert.Null(SharedTestSeams.ScratchDirectoryObserver);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ScratchDirectoryObserver_IsIsolatedPerAsyncFlow()
    {
        Assert.Null(SharedTestSeams.ScratchDirectoryObserver);

        Action<string>? parentObserver = _ => { };
        SharedTestSeams.ScratchDirectoryObserver = parentObserver;
        try
        {
            Action<string>? inherited = await Task.Run(async () =>
            {
                Action<string>? inheritedObserver = SharedTestSeams.ScratchDirectoryObserver;
                SharedTestSeams.ScratchDirectoryObserver = null;
                await Task.Yield();
                Assert.Null(SharedTestSeams.ScratchDirectoryObserver);
                return inheritedObserver;
            });

            Assert.Same(parentObserver, inherited);
            Assert.Same(parentObserver, SharedTestSeams.ScratchDirectoryObserver);
        }
        finally
        {
            SharedTestSeams.ScratchDirectoryObserver = null;
        }
    }
}
