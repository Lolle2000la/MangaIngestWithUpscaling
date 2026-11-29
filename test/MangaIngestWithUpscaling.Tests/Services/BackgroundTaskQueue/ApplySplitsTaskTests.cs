using System;
using System.IO;
using MangaIngestWithUpscaling.Services.Analysis;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Xunit;

namespace MangaIngestWithUpscaling.Tests.Services.BackgroundTaskQueue;

public class ApplySplitsTaskTests
{
    private const string LibraryPath = "/srv/libraries/not-upscaled/Test Manga/ch1.cbz";

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ProcessAsync_WhenApplyFails_SetsTheStateFailed()
    {
        // Regression guard: a failed apply left the chapter stuck at Processing (RetryFor is 0 and the
        // UI only offers the action from Detected), wedging it until the DB was edited.
        var splitApplication = Substitute.For<ISplitApplicationService>();
        splitApplication
            .ApplySplitsAsync(Arg.Any<int>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException(new InvalidOperationException("boom")));
        var stateManager = Substitute.For<ISplitProcessingStateManager>();

        using var provider = new ServiceCollection()
            .AddLogging()
            .AddSingleton(splitApplication)
            .AddSingleton(stateManager)
            .BuildServiceProvider();

        var task = new ApplySplitsTask(7, 1);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            task.ProcessAsync(provider, TestContext.Current.CancellationToken)
        );

        await stateManager
            .Received(1)
            .SetFailedAsync(
                7,
                1,
                "Rebuilding the chapter's archive failed.",
                null,
                null,
                Arg.Any<CancellationToken>()
            );
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ProcessAsync_WhenTheArchiveIsMissing_StoresNoPathInTheStateMessage()
    {
        // SplitApplicationService throws FileNotFoundException with a message naming the server's absolute
        // library path. That column is rendered in the chapter table, so the path and the raw exception
        // text must stay in the log while the stored reason says what a user can act on.
        var splitApplication = Substitute.For<ISplitApplicationService>();
        splitApplication
            .ApplySplitsAsync(Arg.Any<int>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(
                Task.FromException(
                    new FileNotFoundException($"Original chapter file not found at {LibraryPath}.")
                )
            );
        var stateManager = Substitute.For<ISplitProcessingStateManager>();

        using var provider = new ServiceCollection()
            .AddLogging()
            .AddSingleton(splitApplication)
            .AddSingleton(stateManager)
            .BuildServiceProvider();

        var task = new ApplySplitsTask(7, 1);

        await Assert.ThrowsAsync<FileNotFoundException>(() =>
            task.ProcessAsync(provider, TestContext.Current.CancellationToken)
        );

        await stateManager
            .Received(1)
            .SetFailedAsync(
                7,
                1,
                Arg.Is<string?>(reason =>
                    reason != null
                    && reason.Contains("could not be found")
                    && !reason.Contains("/srv/libraries")
                    && !reason.Contains(".cbz")
                ),
                null,
                null,
                Arg.Any<CancellationToken>()
            );
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ProcessAsync_WhenApplyFails_LogsTheRawException()
    {
        // The detail has to survive somewhere: the stored reason is a summary, so the exception text —
        // including the absolute path — must be in the log.
        var splitApplication = Substitute.For<ISplitApplicationService>();
        splitApplication
            .ApplySplitsAsync(Arg.Any<int>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(
                Task.FromException(
                    new FileNotFoundException($"Original chapter file not found at {LibraryPath}.")
                )
            );
        var stateManager = Substitute.For<ISplitProcessingStateManager>();
        var logger = Substitute.For<ILogger<ApplySplitsTask>>();

        using var provider = new ServiceCollection()
            .AddLogging()
            .AddSingleton(splitApplication)
            .AddSingleton(stateManager)
            .AddSingleton(logger)
            .BuildServiceProvider();

        var task = new ApplySplitsTask(7, 1);

        await Assert.ThrowsAsync<FileNotFoundException>(() =>
            task.ProcessAsync(provider, TestContext.Current.CancellationToken)
        );

        logger
            .Received(1)
            .Log(
                LogLevel.Error,
                Arg.Any<EventId>(),
                Arg.Is<object>(state => state.ToString()!.Contains("chapter 7")),
                Arg.Is<Exception>(ex =>
                    ex is FileNotFoundException && ex.Message.Contains(LibraryPath)
                ),
                Arg.Any<Func<object, Exception?, string>>()
            );
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ProcessAsync_WhenApplyIsCancelled_DoesNotMarkTheStateFailed()
    {
        // Cancellation is not a failure; the requeue path owns the state.
        var splitApplication = Substitute.For<ISplitApplicationService>();
        splitApplication
            .ApplySplitsAsync(Arg.Any<int>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException(new OperationCanceledException()));
        var stateManager = Substitute.For<ISplitProcessingStateManager>();

        using var provider = new ServiceCollection()
            .AddLogging()
            .AddSingleton(splitApplication)
            .AddSingleton(stateManager)
            .BuildServiceProvider();

        var task = new ApplySplitsTask(7, 1);

        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            task.ProcessAsync(provider, TestContext.Current.CancellationToken)
        );

        await stateManager
            .DidNotReceiveWithAnyArgs()
            .SetFailedAsync(
                default,
                default,
                default,
                default,
                default,
                TestContext.Current.CancellationToken
            );
    }
}
