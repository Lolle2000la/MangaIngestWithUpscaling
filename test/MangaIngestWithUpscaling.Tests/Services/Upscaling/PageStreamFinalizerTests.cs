using MangaIngestWithUpscaling.Services.Upscaling;
using MangaIngestWithUpscaling.Shared.Configuration;
using MangaIngestWithUpscaling.Shared.Services.Upscaling;
using MangaIngestWithUpscaling.Shared.Services.Upscaling.Spool;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Xunit;

namespace MangaIngestWithUpscaling.Tests.Services.Upscaling;

public class PageStreamFinalizerTests
{
    private static readonly PageStreamFinalizeTexts Texts = PageStreamFinalizeTexts.UpscaleAssembly;

    [Fact]
    [Trait("Category", "Unit")]
    public async Task FinalizeAsync_WhenTheSessionIsNotComplete_ReturnsNotComplete()
    {
        var spool = Substitute.For<IPageSpoolStore>();
        spool.IsComplete(Arg.Any<PageStreamSession>()).Returns(false);
        PageStreamSession session = Session();
        bool finalized = false;

        PageStreamFinalizeOutcome outcome = await Finalizer(spool)
            .FinalizeAsync(
                session,
                session.Identity,
                () =>
                {
                    finalized = true;
                    return Task.CompletedTask;
                },
                (_, _) => { },
                (_, _) => Task.CompletedTask,
                Texts
            );

        Assert.Equal(PageStreamFinalizeStatus.NotComplete, outcome.Status);
        Assert.False(finalized);
        spool.DidNotReceive().TryBeginAssembly(Arg.Any<PageStreamSession>(), Arg.Any<string>());
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task FinalizeAsync_WhenAnIncompleteSessionIdentityRaced_ReturnsIdentityRaced()
    {
        var spool = Substitute.For<IPageSpoolStore>();
        spool.IsComplete(Arg.Any<PageStreamSession>()).Returns(false);
        PageStreamSession session = Session();
        bool finalized = false;

        // A concurrent manifest reset the session, so the just-committed page was discarded: the
        // incomplete session must not be reported as NotComplete (which the handlers map to success).
        PageStreamFinalizeOutcome outcome = await Finalizer(spool)
            .FinalizeAsync(
                session,
                "a-different-identity",
                () =>
                {
                    finalized = true;
                    return Task.CompletedTask;
                },
                (_, _) => { },
                (_, _) => Task.CompletedTask,
                Texts
            );

        Assert.Equal(PageStreamFinalizeStatus.IdentityRaced, outcome.Status);
        Assert.False(finalized);
        spool.DidNotReceive().TryBeginAssembly(Arg.Any<PageStreamSession>(), Arg.Any<string>());
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task FinalizeAsync_WhenAnIncompleteSessionWasFinalized_ReturnsFinalized()
    {
        var spool = Substitute.For<IPageSpoolStore>();
        spool.IsComplete(Arg.Any<PageStreamSession>()).Returns(false);
        spool.IsFinalized(Arg.Any<PageStreamSession>()).Returns(true);
        PageStreamSession session = Session();

        PageStreamFinalizeOutcome outcome = await Finalizer(spool)
            .FinalizeAsync(
                session,
                session.Identity,
                () => Task.CompletedTask,
                (_, _) => { },
                (_, _) => Task.CompletedTask,
                Texts
            );

        Assert.Equal(PageStreamFinalizeStatus.Finalized, outcome.Status);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task FinalizeAsync_WhenTheFinalizeSucceeds_ReturnsFinalizedSuccessfully()
    {
        var spool = Complete();
        PageStreamSession session = Session();
        var dropped = new List<(PageStreamSession Session, PageSpoolState State)>();

        PageStreamFinalizeOutcome outcome = await Finalizer(spool)
            .FinalizeAsync(
                session,
                session.Identity,
                () => Task.CompletedTask,
                (droppedSession, state) => dropped.Add((droppedSession, state)),
                (_, _) => Task.CompletedTask,
                Texts
            );

        Assert.Equal(PageStreamFinalizeStatus.FinalizedSuccessfully, outcome.Status);
        Assert.Equal(new[] { (session, PageSpoolState.Published) }, dropped);
        spool.Received(1).EndAssembly(session);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task FinalizeAsync_WhenTheFinalizeMustRestartWithAReset_DropsTheSpool()
    {
        var spool = Complete();
        PageStreamSession session = Session();
        var dropped = new List<(PageStreamSession Session, PageSpoolState State)>();

        PageStreamFinalizeOutcome outcome = await Finalizer(spool)
            .FinalizeAsync(
                session,
                session.Identity,
                () => throw new PageStreamRestartException("source changed", resetSpool: true),
                (droppedSession, state) => dropped.Add((droppedSession, state)),
                (_, _) => Task.CompletedTask,
                Texts
            );

        Assert.Equal(PageStreamFinalizeStatus.Restart, outcome.Status);
        Assert.True(outcome.ResetSpool);
        Assert.Equal(new[] { (session, PageSpoolState.Abandoned) }, dropped);
        spool.DidNotReceive().ForgetMissingPages(Arg.Any<PageStreamSession>());
        spool.Received(1).EndAssembly(session);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task FinalizeAsync_WhenTheFinalizeMustRestartWithoutAReset_KeepsTheSpool()
    {
        var spool = Complete();
        PageStreamSession session = Session();
        var dropped = new List<(PageStreamSession Session, PageSpoolState State)>();

        PageStreamFinalizeOutcome outcome = await Finalizer(spool)
            .FinalizeAsync(
                session,
                session.Identity,
                () => throw new PageStreamRestartException("a spooled page is missing"),
                (droppedSession, state) => dropped.Add((droppedSession, state)),
                (_, _) => Task.CompletedTask,
                Texts
            );

        Assert.Equal(PageStreamFinalizeStatus.Restart, outcome.Status);
        Assert.False(outcome.ResetSpool);
        Assert.Empty(dropped);
        spool.Received(1).ForgetMissingPages(session);
        spool.Received(1).EndAssembly(session);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task FinalizeAsync_WhenTheFinalizeHitsAnIoFailure_ReturnsTransientFailure()
    {
        var spool = Complete();
        PageStreamSession session = Session();
        var dropped = new List<(PageStreamSession Session, PageSpoolState State)>();
        var failures = new List<(int TaskId, string Message)>();

        PageStreamFinalizeOutcome outcome = await Finalizer(spool)
            .FinalizeAsync(
                session,
                session.Identity,
                () => throw new IOException("disk full"),
                (droppedSession, state) => dropped.Add((droppedSession, state)),
                (taskId, message) =>
                {
                    failures.Add((taskId, message));
                    return Task.CompletedTask;
                },
                Texts
            );

        Assert.Equal(PageStreamFinalizeStatus.TransientFailure, outcome.Status);
        Assert.False(outcome.ResetSpool);
        Assert.Empty(dropped);
        spool.DidNotReceive().ForgetMissingPages(Arg.Any<PageStreamSession>());
        Assert.Empty(failures);
        spool.Received(1).EndAssembly(session);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task FinalizeAsync_WhenAnAggregateWrapsAPermanentThenIoFailure_ReturnsTransientFailure()
    {
        // The IO failure is the second sibling of an AggregateException, invisible to a walk that only
        // follows InnerException (which surfaces the permanent first sibling). The spool must still be
        // kept and the task retried, exactly as for a directly-thrown IOException.
        var spool = Complete();
        PageStreamSession session = Session();
        var failures = new List<(int TaskId, string Message)>();
        var aggregate = new AggregateException(
            new InvalidOperationException("permanent"),
            new IOException("disk full")
        );

        PageStreamFinalizeOutcome outcome = await Finalizer(spool)
            .FinalizeAsync(
                session,
                session.Identity,
                () => throw aggregate,
                (_, _) => { },
                (taskId, message) =>
                {
                    failures.Add((taskId, message));
                    return Task.CompletedTask;
                },
                Texts
            );

        Assert.Equal(PageStreamFinalizeStatus.TransientFailure, outcome.Status);
        Assert.Empty(failures);
        spool.Received(1).EndAssembly(session);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task FinalizeAsync_WhenTheFinalizeFailsGenerically_MarksTheTaskFailed()
    {
        var spool = Complete();
        PageStreamSession session = Session();
        var failures = new List<(int TaskId, string Message)>();
        var dropped = new List<(PageStreamSession Session, PageSpoolState State)>();

        PageStreamFinalizeOutcome outcome = await Finalizer(spool)
            .FinalizeAsync(
                session,
                session.Identity,
                () => throw new InvalidOperationException("boom"),
                (droppedSession, state) => dropped.Add((droppedSession, state)),
                (taskId, message) =>
                {
                    failures.Add((taskId, message));
                    return Task.CompletedTask;
                },
                Texts
            );

        Assert.Equal(PageStreamFinalizeStatus.TerminalFailure, outcome.Status);
        (int taskId, string message) = Assert.Single(failures);
        Assert.Equal(session.TaskId, taskId);
        Assert.Equal("Assembling the chapter failed: boom", message);
        Assert.Equal(new[] { (session, PageSpoolState.Abandoned) }, dropped);
        spool.Received(1).EndAssembly(session);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task FinalizeAsync_SealsTheAttemptWithoutDeletingItsDirectory()
    {
        string spoolDirectory = Directory.CreateTempSubdirectory("finalizer_spool").FullName;
        var spool = new PageStreamSpool(
            NullLogger<PageStreamSpool>.Instance,
            Options.Create(new UpscalerConfig { SpoolDirectory = spoolDirectory })
        );
        try
        {
            PageStreamSession session = await spool.GetOrCreateSessionAsync(
                7,
                "content",
                "engine",
                [new SpoolPageDescriptor(0, "001.jpg", "001.webp")],
                sourcePath: string.Empty,
                destinationIdentity: null,
                cancellationToken: TestContext.Current.CancellationToken
            );
            await spool.WritePageAsync(
                session,
                0,
                new MemoryStream(new byte[] { 1, 2, 3 }),
                TestContext.Current.CancellationToken
            );

            PageStreamFinalizeOutcome outcome = await Finalizer(spool)
                .FinalizeAsync(
                    session,
                    session.Identity,
                    () => Task.CompletedTask,
                    (sealedSession, state) => spool.SealSession(sealedSession, state),
                    (_, _) => Task.CompletedTask,
                    Texts
                );

            Assert.Equal(PageStreamFinalizeStatus.FinalizedSuccessfully, outcome.Status);
            Assert.Null(spool.TryGetSession(7));
            // Sealing records the terminal state and releases the lock, but keeps the attempt
            // directory on disk for the sweep rather than deleting a chapter's worth of pages inline.
            Assert.True(Directory.Exists(session.Directory));
            Assert.Equal(
                PageSpoolState.Published.ToString(),
                File.ReadAllText(Path.Combine(session.Directory, "STATE")).Trim()
            );
        }
        finally
        {
            spool.ShutdownGracefully();
            try
            {
                Directory.Delete(spoolDirectory, recursive: true);
            }
            catch (IOException)
            {
                // Best-effort cleanup of the per-test temp directory.
            }
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task FinalizeAsync_WhenTheFinalizeIsCancelled_ReturnsTransientFailureAndKeepsTheSpoolRetryable()
    {
        var spool = Complete();
        PageStreamSession session = Session();
        var dropped = new List<(PageStreamSession Session, PageSpoolState State)>();
        var failures = new List<(int TaskId, string Message)>();
        PageStreamFinalizer finalizer = Finalizer(spool);

        PageStreamFinalizeOutcome outcome = await finalizer.FinalizeAsync(
            session,
            session.Identity,
            () => throw new OperationCanceledException("request cancelled"),
            (droppedSession, state) => dropped.Add((droppedSession, state)),
            (taskId, message) =>
            {
                failures.Add((taskId, message));
                return Task.CompletedTask;
            },
            Texts
        );

        Assert.Equal(PageStreamFinalizeStatus.TransientFailure, outcome.Status);
        Assert.False(outcome.ResetSpool);
        Assert.Equal("request cancelled", outcome.Message);
        Assert.Empty(dropped);
        Assert.Empty(failures);
        spool.DidNotReceive().ForgetMissingPages(Arg.Any<PageStreamSession>());
        spool.Received(1).EndAssembly(session);

        // The claim was released and the spool kept, so a later retry can finalize the session.
        PageStreamFinalizeOutcome retry = await finalizer.FinalizeAsync(
            session,
            session.Identity,
            () => Task.CompletedTask,
            (droppedSession, state) => dropped.Add((droppedSession, state)),
            (taskId, message) =>
            {
                failures.Add((taskId, message));
                return Task.CompletedTask;
            },
            Texts
        );

        Assert.Equal(PageStreamFinalizeStatus.FinalizedSuccessfully, retry.Status);
        Assert.Equal(new[] { (session, PageSpoolState.Published) }, dropped);
        Assert.Empty(failures);
        spool.Received(2).EndAssembly(session);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task FinalizeAsync_OnAResetRestart_SealsAbandonedAndKeepsTheDirectory()
    {
        string spoolDirectory = Directory.CreateTempSubdirectory("finalizer_spool_reset").FullName;
        var spool = new PageStreamSpool(
            NullLogger<PageStreamSpool>.Instance,
            Options.Create(new UpscalerConfig { SpoolDirectory = spoolDirectory })
        );
        try
        {
            PageStreamSession session = await spool.GetOrCreateSessionAsync(
                8,
                "content",
                "engine",
                [new SpoolPageDescriptor(0, "001.jpg", "001.webp")],
                sourcePath: string.Empty,
                destinationIdentity: null,
                cancellationToken: TestContext.Current.CancellationToken
            );
            await spool.WritePageAsync(
                session,
                0,
                new MemoryStream(new byte[] { 1, 2, 3 }),
                TestContext.Current.CancellationToken
            );

            PageStreamFinalizeOutcome outcome = await Finalizer(spool)
                .FinalizeAsync(
                    session,
                    session.Identity,
                    () => throw new PageStreamRestartException("source changed", resetSpool: true),
                    (sealedSession, state) => spool.SealSession(sealedSession, state),
                    (_, _) => Task.CompletedTask,
                    Texts
                );

            Assert.Equal(PageStreamFinalizeStatus.Restart, outcome.Status);
            Assert.True(outcome.ResetSpool);
            Assert.Null(spool.TryGetSession(8));
            Assert.True(Directory.Exists(session.Directory));
            Assert.Equal(
                PageSpoolState.Abandoned.ToString(),
                File.ReadAllText(Path.Combine(session.Directory, "STATE")).Trim()
            );
        }
        finally
        {
            spool.ShutdownGracefully();
            try
            {
                Directory.Delete(spoolDirectory, recursive: true);
            }
            catch (IOException)
            {
                // Best-effort cleanup of the per-test temp directory.
            }
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task FinalizeAsync_WhenAnAggregateWrapsACancellation_ReturnsTransientFailureWithoutFailingTheTask()
    {
        var spool = Complete();
        PageStreamSession session = Session();
        var dropped = new List<(PageStreamSession Session, PageSpoolState State)>();
        var failures = new List<(int TaskId, string Message)>();
        var aggregate = new AggregateException(
            new InvalidOperationException("permanent"),
            new OperationCanceledException("cancelled")
        );

        PageStreamFinalizeOutcome outcome = await Finalizer(spool)
            .FinalizeAsync(
                session,
                session.Identity,
                () => throw aggregate,
                (droppedSession, state) => dropped.Add((droppedSession, state)),
                (taskId, message) =>
                {
                    failures.Add((taskId, message));
                    return Task.CompletedTask;
                },
                Texts
            );

        Assert.Equal(PageStreamFinalizeStatus.TransientFailure, outcome.Status);
        Assert.False(outcome.ResetSpool);
        Assert.Empty(dropped);
        Assert.Empty(failures);
        spool.Received(1).EndAssembly(session);
    }

    private static PageStreamFinalizer Finalizer(IPageSpoolStore spool) =>
        new(spool, NullLogger<PageStreamFinalizer>.Instance);

    private static IPageSpoolStore Complete()
    {
        var spool = Substitute.For<IPageSpoolStore>();
        spool.IsComplete(Arg.Any<PageStreamSession>()).Returns(true);
        spool.TryBeginAssembly(Arg.Any<PageStreamSession>(), Arg.Any<string>()).Returns(true);
        return spool;
    }

    /// <summary>
    /// Builds a session backed by a real (empty) attempt in a throwaway directory: the finalizer
    /// only reads <see cref="PageStreamSession.TaskId"/> and <see cref="PageStreamSession.Identity"/>,
    /// but the session constructor requires the attempt handle it wraps.
    /// </summary>
    private static PageStreamSession Session()
    {
        string directory = Directory.CreateTempSubdirectory("finalizer_session").FullName;
        PageSpoolAttemptLock attemptLock = PageSpoolAttemptLock.Acquire(directory);
        PageSpoolAttempt attempt = new(
            "server-7",
            "attempt-finalizer-test",
            directory,
            new PageSpoolManifest { TaskKey = "server-7", AttemptId = "attempt-finalizer-test" },
            1024 * 1024,
            attemptLock,
            adopted: false
        );
        return new PageStreamSession(7, "content", "engine", 1, attempt);
    }
}
