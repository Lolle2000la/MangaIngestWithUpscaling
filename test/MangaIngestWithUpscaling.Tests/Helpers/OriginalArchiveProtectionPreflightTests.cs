using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Helpers;
using MangaIngestWithUpscaling.Shared.Helpers;
using MangaIngestWithUpscaling.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace MangaIngestWithUpscaling.Tests.Helpers;

/// <summary>
///     Pins the optimistic read-only preflight helper: a mutation-version advance published while
///     an index loads or while the caller evaluates is retried a bounded number of times under a
///     brief shared read lease, a permanently advancing stamp fails closed with the canonical
///     stale reason without ever evaluating the stale index, and the helper never publishes a
///     mutation version.
/// </summary>
public class OriginalArchiveProtectionPreflightTests : IAsyncDisposable
{
    private readonly TestDatabase _database = TestDatabaseFactory.Create();
    private readonly string _tempRoot = Directory
        .CreateTempSubdirectory("preflight-helper-")
        .FullName;

    public async ValueTask DisposeAsync()
    {
        await _database.DisposeAsync();
        if (Directory.Exists(_tempRoot))
        {
            Directory.Delete(_tempRoot, true);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task Evaluate_PreMutationSnapshot_StillRefusesCandidateAsCanonicalStaleForBothEvaluators()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (_, int chapterId, string originalPath, string upscaledDistinctPath, string?[] roots) =
            await SeedAsync(ct);
        OriginalArchiveIndex ownOriginalSnapshot = OriginalArchiveIndex.FromEntries(
            [new OriginalArchiveEntry(chapterId, originalPath)],
            libraryRoots: roots
        );
        OriginalArchiveIndex upscaledDistinctSnapshot = OriginalArchiveIndex.FromEntries(
            [new OriginalArchiveEntry(chapterId, originalPath)],
            libraryRoots: roots
        );

        Assert.Null(ownOriginalSnapshot.GetMutationStaleReason());
        Assert.Null(upscaledDistinctSnapshot.GetMutationStaleReason());
        LibraryArchiveMutationGate.MarkLibraryMutated(roots);

        ArchiveDecision ownOriginal = ownOriginalSnapshot.Evaluate(
            originalPath,
            chapterId,
            operationTargetsOwnOriginal: true,
            NullLogger.Instance
        );
        Assert.Equal(ArchiveMutationDecision.Refuse, ownOriginal.Action);
        Assert.Equal(LibraryMutationStamp.StaleLibraryMutationReason, ownOriginal.Reason);
        ArchiveDecision upscaledDistinct = upscaledDistinctSnapshot.Evaluate(
            upscaledDistinctPath,
            chapterId,
            operationTargetsOwnOriginal: false,
            NullLogger.Instance
        );
        Assert.Equal(ArchiveMutationDecision.Refuse, upscaledDistinct.Action);
        Assert.Equal(LibraryMutationStamp.StaleLibraryMutationReason, upscaledDistinct.Reason);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task EvaluateAsync_WhenMutationAdvancesDuringLoad_RetriesAndInvokesResolveAndEvaluateEachAttempt()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (Library library, _, _, _, string?[] roots) = await SeedAsync(ct);
        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        int hookCalls = 0;
        int resolveCalls = 0;
        int evaluateCalls = 0;
        long versionBefore = MutationGateTestSupport.Version(roots);
        OriginalArchiveIndex.SetAfterMutationStampCapturedHookForTests(db, () =>
        {
            if (Interlocked.Increment(ref hookCalls) == 1)
            {
                LibraryArchiveMutationGate.MarkLibraryMutated(roots);
            }
        });
        try
        {
            OriginalArchivePreflightEvaluation<int> evaluation =
                await OriginalArchiveProtectionPreflight.EvaluateAsync(
                    db,
                    _ =>
                    {
                        Interlocked.Increment(ref resolveCalls);
                        return Task.FromResult<Library?>(library);
                    },
                    NullLogger.Instance,
                    (index, refreshed, _) =>
                    {
                        Assert.NotNull(index);
                        Assert.Same(library, refreshed);
                        return Task.FromResult(Interlocked.Increment(ref evaluateCalls));
                    },
                    ct
                );

            Assert.True(evaluation.Succeeded);
            Assert.Null(evaluation.RefusalReason);
            Assert.Equal(2, hookCalls);
            Assert.Equal(3, resolveCalls);
            Assert.Equal(1, evaluateCalls);
            Assert.Equal(1, evaluation.Value);
            Assert.Single(evaluation.Indexes);
            Assert.True(evaluation.Indexes.ContainsKey(library.Id));
            Assert.NotNull(evaluation.Index);
            Assert.True(evaluation.Index!.IsComplete, evaluation.Index.FailureReason);
            Assert.Null(evaluation.Index.GetMutationStaleReason());
            Assert.True(MutationGateTestSupport.Version(roots) > versionBefore);
            Assert.False(LibraryArchiveMutationGate.IsTracked(library.NotUpscaledLibraryPath));
            Assert.False(LibraryArchiveMutationGate.IsTracked(library.UpscaledLibraryPath));
        }
        finally
        {
            OriginalArchiveIndex.SetAfterMutationStampCapturedHookForTests(db, null);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task EvaluateAsync_WithValidReusableSnapshot_ReusesWithoutLoading()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (Library library, _, _, _, string?[] roots) = await SeedAsync(ct);
        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        OriginalArchiveIndex reusable = await OriginalArchiveIndex.LoadForLibraryAsync(
            db,
            library,
            ct
        );
        long versionBefore = MutationGateTestSupport.Version(roots);
        int hookCalls = 0;
        int evaluateCalls = 0;
        OriginalArchiveIndex.SetAfterMutationStampCapturedHookForTests(db, () =>
            Interlocked.Increment(ref hookCalls)
        );
        try
        {
            OriginalArchivePreflightEvaluation<int> evaluation =
                await OriginalArchiveProtectionPreflight.EvaluateAsync(
                    db,
                    _ => Task.FromResult<Library?>(library),
                    NullLogger.Instance,
                    (index, _, _) =>
                    {
                        Assert.Same(reusable, index);
                        return Task.FromResult(Interlocked.Increment(ref evaluateCalls));
                    },
                    ct,
                    reusable
                );

            Assert.True(evaluation.Succeeded);
            Assert.Equal(0, hookCalls);
            Assert.Equal(1, evaluateCalls);
            Assert.Same(reusable, evaluation.Index);
            Assert.False(reusable.IsStale);
            Assert.Equal(versionBefore, MutationGateTestSupport.Version(roots));
            Assert.False(LibraryArchiveMutationGate.IsTracked(library.NotUpscaledLibraryPath));
            Assert.False(LibraryArchiveMutationGate.IsTracked(library.UpscaledLibraryPath));
            Assert.Equal(versionBefore, MutationGateTestSupport.Version(roots));
            Assert.False(LibraryArchiveMutationGate.IsTracked(library.NotUpscaledLibraryPath));
            Assert.False(LibraryArchiveMutationGate.IsTracked(library.UpscaledLibraryPath));
        }
        finally
        {
            OriginalArchiveIndex.SetAfterMutationStampCapturedHookForTests(db, null);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task EvaluateAsync_WithStaleReusableSnapshot_InvalidatesAndLoadsFresh()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (Library library, _, _, _, string?[] roots) = await SeedAsync(ct);
        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        OriginalArchiveIndex reusable = await OriginalArchiveIndex.LoadForLibraryAsync(
            db,
            library,
            ct
        );
        LibraryArchiveMutationGate.MarkLibraryMutated(roots);
        int hookCalls = 0;
        int evaluateCalls = 0;
        OriginalArchiveIndex.SetAfterMutationStampCapturedHookForTests(db, () =>
            Interlocked.Increment(ref hookCalls)
        );
        try
        {
            OriginalArchivePreflightEvaluation<int> evaluation =
                await OriginalArchiveProtectionPreflight.EvaluateAsync(
                    db,
                    _ => Task.FromResult<Library?>(library),
                    NullLogger.Instance,
                    (index, _, _) =>
                    {
                        Assert.NotSame(reusable, index);
                        return Task.FromResult(Interlocked.Increment(ref evaluateCalls));
                    },
                    ct,
                    reusable
                );

            Assert.True(evaluation.Succeeded);
            Assert.Equal(1, hookCalls);
            Assert.Equal(1, evaluateCalls);
            Assert.True(reusable.IsStale);
            Assert.NotNull(evaluation.Index);
            Assert.False(evaluation.Index!.IsStale);
            Assert.Null(evaluation.Index.GetMutationStaleReason());
        }
        finally
        {
            OriginalArchiveIndex.SetAfterMutationStampCapturedHookForTests(db, null);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task EvaluateAsync_WhenMutationPublishesDuringEvaluate_PostValidationRetriesAndSucceeds()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (Library library, _, _, _, string?[] roots) = await SeedAsync(ct);
        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        int hookCalls = 0;
        int evaluateCalls = 0;
        OriginalArchiveIndex.SetAfterMutationStampCapturedHookForTests(db, () =>
            Interlocked.Increment(ref hookCalls)
        );
        try
        {
            OriginalArchivePreflightEvaluation<int> evaluation =
                await OriginalArchiveProtectionPreflight.EvaluateAsync(
                    db,
                    _ => Task.FromResult<Library?>(library),
                    NullLogger.Instance,
                    (index, _, _) =>
                    {
                        int call = Interlocked.Increment(ref evaluateCalls);
                        if (call == 1)
                        {
                            LibraryArchiveMutationGate.MarkLibraryMutated(roots);
                        }

                        return Task.FromResult(call);
                    },
                    ct
                );

            Assert.True(evaluation.Succeeded);
            Assert.Equal(2, evaluateCalls);
            Assert.Equal(2, hookCalls);
            Assert.Equal(2, evaluation.Value);
            Assert.NotNull(evaluation.Index);
            Assert.Null(evaluation.Index!.GetMutationStaleReason());
            Assert.False(LibraryArchiveMutationGate.IsTracked(library.NotUpscaledLibraryPath));
        }
        finally
        {
            OriginalArchiveIndex.SetAfterMutationStampCapturedHookForTests(db, null);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task EvaluateAsync_WhenEveryLoadAdvancesMutation_ReturnsCanonicalStaleReasonAfterMaxAttempts()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (Library library, _, _, _, string?[] roots) = await SeedAsync(ct);
        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        int hookCalls = 0;
        int evaluateCalls = 0;
        OriginalArchiveIndex.SetAfterMutationStampCapturedHookForTests(db, () =>
        {
            Interlocked.Increment(ref hookCalls);
            LibraryArchiveMutationGate.MarkLibraryMutated(roots);
        });
        try
        {
            OriginalArchivePreflightEvaluation<int> evaluation =
                await OriginalArchiveProtectionPreflight.EvaluateAsync(
                    db,
                    _ => Task.FromResult<Library?>(library),
                    NullLogger.Instance,
                    (_, _, _) =>
                    {
                        Interlocked.Increment(ref evaluateCalls);
                        return Task.FromResult(1);
                    },
                    ct
                );

            Assert.False(evaluation.Succeeded);
            Assert.Equal(LibraryMutationStamp.StaleLibraryMutationReason, evaluation.RefusalReason);
            Assert.Equal(OriginalArchiveProtectionPreflight.MaxLoadAttempts + 1, hookCalls);
            Assert.Equal(0, evaluateCalls);
            Assert.Empty(evaluation.Indexes);
            Assert.Null(evaluation.Index);
            Assert.False(LibraryArchiveMutationGate.IsTracked(library.NotUpscaledLibraryPath));
            Assert.False(LibraryArchiveMutationGate.IsTracked(library.UpscaledLibraryPath));
        }
        finally
        {
            OriginalArchiveIndex.SetAfterMutationStampCapturedHookForTests(db, null);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task EvaluateAsync_WhenEveryPostValidationAdvancesMutation_ReturnsCanonicalStaleReasonAfterMaxAttempts()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (Library library, _, _, _, string?[] roots) = await SeedAsync(ct);
        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        int hookCalls = 0;
        int evaluateCalls = 0;
        OriginalArchiveIndex.SetAfterMutationStampCapturedHookForTests(db, () =>
            Interlocked.Increment(ref hookCalls)
        );
        try
        {
            OriginalArchivePreflightEvaluation<int> evaluation =
                await OriginalArchiveProtectionPreflight.EvaluateAsync(
                    db,
                    _ => Task.FromResult<Library?>(library),
                    NullLogger.Instance,
                    (_, _, _) =>
                    {
                        LibraryArchiveMutationGate.MarkLibraryMutated(roots);
                        return Task.FromResult(Interlocked.Increment(ref evaluateCalls));
                    },
                    ct
                );

            Assert.False(evaluation.Succeeded);
            Assert.Equal(LibraryMutationStamp.StaleLibraryMutationReason, evaluation.RefusalReason);
            Assert.Equal(OriginalArchiveProtectionPreflight.MaxLoadAttempts + 1, evaluateCalls);
            Assert.Equal(OriginalArchiveProtectionPreflight.MaxLoadAttempts + 1, hookCalls);
            Assert.Empty(evaluation.Indexes);
            Assert.False(LibraryArchiveMutationGate.IsTracked(library.NotUpscaledLibraryPath));
        }
        finally
        {
            OriginalArchiveIndex.SetAfterMutationStampCapturedHookForTests(db, null);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task EvaluateAsync_WhenResolveReturnsNull_FailsClosedWithUnavailableReason()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (Library library, _, _, _, _) = await SeedAsync(ct);
        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        int evaluateCalls = 0;
        OriginalArchivePreflightEvaluation<int> evaluation =
            await OriginalArchiveProtectionPreflight.EvaluateAsync(
                db,
                _ => Task.FromResult<Library?>(null),
                NullLogger.Instance,
                (_, _, _) =>
                {
                    Interlocked.Increment(ref evaluateCalls);
                    return Task.FromResult(1);
                },
                ct
            );

        Assert.False(evaluation.Succeeded);
        Assert.Equal(
            OriginalArchiveProtectionPreflight.SessionUnavailableRefusalReason,
            evaluation.RefusalReason
        );
        Assert.Equal(0, evaluateCalls);
        Assert.False(LibraryArchiveMutationGate.IsTracked(library.NotUpscaledLibraryPath));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task EvaluateAsync_WhenSecondResolveReturnsNull_FailsClosedWithUnavailableReasonWithoutRetry()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (Library library, _, _, _, _) = await SeedAsync(ct);
        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        int resolveCalls = 0;
        int evaluateCalls = 0;
        OriginalArchivePreflightEvaluation<int> evaluation =
            await OriginalArchiveProtectionPreflight.EvaluateAsync(
                db,
                _ =>
                {
                    int call = Interlocked.Increment(ref resolveCalls);
                    return Task.FromResult<Library?>(call == 1 ? library : null);
                },
                NullLogger.Instance,
                (_, _, _) =>
                {
                    Interlocked.Increment(ref evaluateCalls);
                    return Task.FromResult(1);
                },
                ct
            );

        Assert.False(evaluation.Succeeded);
        Assert.Equal(
            OriginalArchiveProtectionPreflight.SessionUnavailableRefusalReason,
            evaluation.RefusalReason
        );
        Assert.Equal(2, resolveCalls);
        Assert.Equal(0, evaluateCalls);
        Assert.Empty(evaluation.Indexes);
        Assert.Null(evaluation.Index);
        Assert.False(LibraryArchiveMutationGate.IsTracked(library.NotUpscaledLibraryPath));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task EvaluateAsync_WhenCancelledWhileQueuedForReadLease_ReleasesGateReferences()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (Library library, _, _, _, string?[] roots) = await SeedAsync(ct);
        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        using LibraryArchiveMutationLease writer = await LibraryArchiveMutationGate.AcquireAsync(
            roots,
            ct
        );
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(ct);
        Task<OriginalArchivePreflightEvaluation<int>> evaluationTask =
            OriginalArchiveProtectionPreflight.EvaluateAsync(
                db,
                _ => Task.FromResult<Library?>(library),
                NullLogger.Instance,
                (_, _, _) => Task.FromResult(1),
                cancellation.Token
            );
        await LibraryArchiveMutationGate
            .WaitForReferencesAtLeastAsync(library.NotUpscaledLibraryPath, 2, ct)
            .WaitAsync(TimeSpan.FromSeconds(5), ct);
        Assert.False(evaluationTask.IsCompleted);

        await cancellation.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => evaluationTask);
        Assert.Equal(1, LibraryArchiveMutationGate.ReferencesFor(library.NotUpscaledLibraryPath));
        Assert.Equal(1, LibraryArchiveMutationGate.ReferencesFor(library.UpscaledLibraryPath));
        writer.Dispose();
        Assert.False(LibraryArchiveMutationGate.IsTracked(library.NotUpscaledLibraryPath));
        Assert.False(LibraryArchiveMutationGate.IsTracked(library.UpscaledLibraryPath));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task EvaluateManyAsync_WhenMutationAdvancesDuringLoad_RetriesAndReturnsIndexes()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (Library library1, _, _, _, string?[] roots1) = await SeedAsync(ct);
        (Library library2, _, _, _, string?[] roots2) = await SeedAdditionalLibraryAsync(
            "second-library",
            ct
        );
        string?[] allRoots = [.. roots1, .. roots2];
        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        Library[] libraries = [library1, library2];
        int hookCalls = 0;
        int evaluateCalls = 0;
        OriginalArchiveIndex.SetAfterMutationStampCapturedHookForTests(db, () =>
        {
            if (Interlocked.Increment(ref hookCalls) == 1)
            {
                LibraryArchiveMutationGate.MarkLibraryMutated(allRoots);
            }
        });
        try
        {
            OriginalArchivePreflightEvaluation<int> evaluation =
                await OriginalArchiveProtectionPreflight.EvaluateManyAsync(
                    db,
                    _ => Task.FromResult<IReadOnlyCollection<Library>>(libraries),
                    NullLogger.Instance,
                    (indexes, _) =>
                    {
                        Assert.Equal(2, indexes.Count);
                        Assert.True(indexes.ContainsKey(library1.Id));
                        Assert.True(indexes.ContainsKey(library2.Id));
                        Assert.Null(indexes[library1.Id].GetMutationStaleReason());
                        Assert.Null(indexes[library2.Id].GetMutationStaleReason());
                        return Task.FromResult(Interlocked.Increment(ref evaluateCalls));
                    },
                    ct
                );

            Assert.True(evaluation.Succeeded);
            Assert.Equal(1, evaluateCalls);
            Assert.Equal(4, hookCalls);
            Assert.Equal(2, evaluation.Indexes.Count);
            Assert.Null(evaluation.Index);
            Assert.False(LibraryArchiveMutationGate.IsTracked(library1.NotUpscaledLibraryPath));
            Assert.False(LibraryArchiveMutationGate.IsTracked(library2.UpscaledLibraryPath));
        }
        finally
        {
            OriginalArchiveIndex.SetAfterMutationStampCapturedHookForTests(db, null);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task EvaluateManyAsync_WhenMutationPublishesDuringEvaluate_RetriesAndSucceeds()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (Library library1, _, _, _, string?[] roots1) = await SeedAsync(ct);
        (Library library2, _, _, _, string?[] roots2) = await SeedAdditionalLibraryAsync(
            "second-library-eval",
            ct
        );
        string?[] allRoots = [.. roots1, .. roots2];
        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        Library[] libraries = [library1, library2];
        int evaluateCalls = 0;
        OriginalArchivePreflightEvaluation<int> evaluation =
            await OriginalArchiveProtectionPreflight.EvaluateManyAsync(
                db,
                _ => Task.FromResult<IReadOnlyCollection<Library>>(libraries),
                NullLogger.Instance,
                (indexes, _) =>
                {
                    int call = Interlocked.Increment(ref evaluateCalls);
                    if (call == 1)
                    {
                        LibraryArchiveMutationGate.MarkLibraryMutated(allRoots);
                    }

                    return Task.FromResult(call);
                },
                ct
            );

        Assert.True(evaluation.Succeeded);
        Assert.Equal(2, evaluateCalls);
        Assert.Equal(2, evaluation.Indexes.Count);
        Assert.False(LibraryArchiveMutationGate.IsTracked(library1.NotUpscaledLibraryPath));
        Assert.False(LibraryArchiveMutationGate.IsTracked(library2.NotUpscaledLibraryPath));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task EvaluateManyAsync_WhenEveryLoadAdvancesMutation_ReturnsCanonicalStaleReasonAfterMaxAttempts()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (Library library1, _, _, _, string?[] roots1) = await SeedAsync(ct);
        (Library library2, _, _, _, string?[] roots2) = await SeedAdditionalLibraryAsync(
            "second-library-stale",
            ct
        );
        string?[] allRoots = [.. roots1, .. roots2];
        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        Library[] libraries = [library1, library2];
        int hookCalls = 0;
        int evaluateCalls = 0;
        OriginalArchiveIndex.SetAfterMutationStampCapturedHookForTests(db, () =>
        {
            Interlocked.Increment(ref hookCalls);
            LibraryArchiveMutationGate.MarkLibraryMutated(allRoots);
        });
        try
        {
            OriginalArchivePreflightEvaluation<int> evaluation =
                await OriginalArchiveProtectionPreflight.EvaluateManyAsync(
                    db,
                    _ => Task.FromResult<IReadOnlyCollection<Library>>(libraries),
                    NullLogger.Instance,
                    (_, _) =>
                    {
                        Interlocked.Increment(ref evaluateCalls);
                        return Task.FromResult(1);
                    },
                    ct
                );

            Assert.False(evaluation.Succeeded);
            Assert.Equal(LibraryMutationStamp.StaleLibraryMutationReason, evaluation.RefusalReason);
            Assert.Equal(0, evaluateCalls);
            Assert.Equal(
                (OriginalArchiveProtectionPreflight.MaxLoadAttempts + 1) * libraries.Length,
                hookCalls
            );
            Assert.Empty(evaluation.Indexes);
            Assert.Equal(2, evaluation.FailedLibraries.Count);
            Assert.All(evaluation.FailedLibraries.Values, reason =>
                Assert.Equal(LibraryMutationStamp.StaleLibraryMutationReason, reason)
            );
            Assert.False(LibraryArchiveMutationGate.IsTracked(library1.NotUpscaledLibraryPath));
            Assert.False(LibraryArchiveMutationGate.IsTracked(library2.UpscaledLibraryPath));
        }
        finally
        {
            OriginalArchiveIndex.SetAfterMutationStampCapturedHookForTests(db, null);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task EvaluateManyAsync_WhenEveryPostValidationAdvancesMutation_ReturnsCanonicalStaleReasonAndFailedLibraries()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (Library library1, _, _, _, string?[] roots1) = await SeedAsync(ct);
        (Library library2, _, _, _, string?[] roots2) = await SeedAdditionalLibraryAsync(
            "second-library-poststale",
            ct
        );
        string?[] allRoots = [.. roots1, .. roots2];
        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        Library[] libraries = [library1, library2];
        int hookCalls = 0;
        int evaluateCalls = 0;
        OriginalArchiveIndex.SetAfterMutationStampCapturedHookForTests(db, () =>
            Interlocked.Increment(ref hookCalls)
        );
        try
        {
            OriginalArchivePreflightEvaluation<int> evaluation =
                await OriginalArchiveProtectionPreflight.EvaluateManyAsync(
                    db,
                    _ => Task.FromResult<IReadOnlyCollection<Library>>(libraries),
                    NullLogger.Instance,
                    (_, _) =>
                    {
                        LibraryArchiveMutationGate.MarkLibraryMutated(allRoots);
                        return Task.FromResult(Interlocked.Increment(ref evaluateCalls));
                    },
                    ct
                );

            Assert.False(evaluation.Succeeded);
            Assert.Equal(LibraryMutationStamp.StaleLibraryMutationReason, evaluation.RefusalReason);
            Assert.Equal(OriginalArchiveProtectionPreflight.MaxLoadAttempts + 1, evaluateCalls);
            Assert.Equal(
                (OriginalArchiveProtectionPreflight.MaxLoadAttempts + 1) * libraries.Length,
                hookCalls
            );
            Assert.Empty(evaluation.Indexes);
            Assert.Equal(2, evaluation.FailedLibraries.Count);
            Assert.Equal(
                LibraryMutationStamp.StaleLibraryMutationReason,
                evaluation.FailedLibraries[library1.Id]
            );
            Assert.Equal(
                LibraryMutationStamp.StaleLibraryMutationReason,
                evaluation.FailedLibraries[library2.Id]
            );
            Assert.False(LibraryArchiveMutationGate.IsTracked(library1.NotUpscaledLibraryPath));
            Assert.False(LibraryArchiveMutationGate.IsTracked(library2.NotUpscaledLibraryPath));
        }
        finally
        {
            OriginalArchiveIndex.SetAfterMutationStampCapturedHookForTests(db, null);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task EvaluateManyAsync_WhenCancelledWhileQueuedForReadLease_ReleasesGateReferences()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (Library library1, _, _, _, string?[] roots1) = await SeedAsync(ct);
        (Library library2, _, _, _, string?[] roots2) = await SeedAdditionalLibraryAsync(
            "second-library-cancel",
            ct
        );
        string?[] allRoots = [.. roots1, .. roots2];
        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        Library[] libraries = [library1, library2];
        using LibraryArchiveMutationLease writer = await LibraryArchiveMutationGate.AcquireAsync(
            allRoots,
            ct
        );
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(ct);
        Task<OriginalArchivePreflightEvaluation<int>> evaluationTask =
            OriginalArchiveProtectionPreflight.EvaluateManyAsync(
                db,
                _ => Task.FromResult<IReadOnlyCollection<Library>>(libraries),
                NullLogger.Instance,
                (_, _) => Task.FromResult(1),
                cancellation.Token
            );
        await LibraryArchiveMutationGate
            .WaitForReferencesAtLeastAsync(library1.NotUpscaledLibraryPath, 2, ct)
            .WaitAsync(TimeSpan.FromSeconds(5), ct);
        Assert.False(evaluationTask.IsCompleted);

        await cancellation.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => evaluationTask);
        Assert.Equal(1, LibraryArchiveMutationGate.ReferencesFor(library1.NotUpscaledLibraryPath));
        Assert.Equal(1, LibraryArchiveMutationGate.ReferencesFor(library2.NotUpscaledLibraryPath));
        writer.Dispose();
        Assert.False(LibraryArchiveMutationGate.IsTracked(library1.NotUpscaledLibraryPath));
        Assert.False(LibraryArchiveMutationGate.IsTracked(library2.NotUpscaledLibraryPath));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task EvaluateManyAsync_WhenResolveReturnsEmpty_FailsClosedWithoutEvaluating()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        int evaluateCalls = 0;
        OriginalArchivePreflightEvaluation<int> evaluation =
            await OriginalArchiveProtectionPreflight.EvaluateManyAsync(
                db,
                _ => Task.FromResult<IReadOnlyCollection<Library>>(Array.Empty<Library>()),
                NullLogger.Instance,
                (_, _) =>
                {
                    Interlocked.Increment(ref evaluateCalls);
                    return Task.FromResult(1);
                },
                ct
            );

        Assert.False(evaluation.Succeeded);
        Assert.Equal(
            OriginalArchiveProtectionPreflight.SessionUnavailableRefusalReason,
            evaluation.RefusalReason
        );
        Assert.Equal(0, evaluateCalls);
        Assert.Empty(evaluation.Indexes);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ReloadChapterGraphAsync_WhenChapterMangaAndLibraryChange_ResolvesCurrentPrincipalsAndLeavesRowsUnchanged()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (_, int chapterId, _, _, _) = await SeedAsync(ct);
        (Library movedLibrary, int otherChapterId, _, _, string?[] movedRoots) =
            await SeedAdditionalLibraryAsync("moved-library", ct);
        const string movedRelativePath = "Moved/Ch1.cbz";
        string movedOriginalPath = Path.Combine(movedRoots[0]!, movedRelativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(movedOriginalPath)!);
        await File.WriteAllBytesAsync(movedOriginalPath, "moved"u8.ToArray(), ct);

        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        Chapter tracked = await db
            .Chapters.Include(c => c.Manga)
                .ThenInclude(m => m.Library)
            .FirstAsync(c => c.Id == chapterId, ct);

        await using (ApplicationDbContext update = await _database.CreateContextAsync(ct))
        {
            Chapter other = await update
                .Chapters.Include(c => c.Manga)
                .FirstAsync(c => c.Id == otherChapterId, ct);
            Manga targetManga = other.Manga;
            targetManga.PrimaryTitle = "Moved Series";
            targetManga.OtherTitles.Add(
                new MangaAlternativeTitle
                {
                    Title = "Moved Alias",
                    Manga = targetManga,
                    MangaId = targetManga.Id,
                }
            );
            Chapter moved = await update.Chapters.FirstAsync(c => c.Id == chapterId, ct);
            moved.MangaId = targetManga.Id;
            moved.RelativePath = movedRelativePath;
            moved.FileName = "Ch1.cbz";
            await update.SaveChangesAsync(ct);
        }

        Library? resolved = await OriginalArchiveProtectionPreflight.ReloadChapterGraphAsync(
            db,
            tracked,
            ct
        );

        Assert.NotNull(resolved);
        Assert.Equal(movedLibrary.Id, resolved!.Id);
        Assert.Equal(movedLibrary.Id, tracked.Manga.Library.Id);
        Assert.Equal("Moved Series", tracked.Manga.PrimaryTitle);
        Assert.Contains(tracked.Manga.OtherTitles, title => title.Title == "Moved Alias");
        Assert.Equal(movedRelativePath, tracked.RelativePath);
        Assert.Equal("Ch1.cbz", tracked.FileName);
        Assert.Equal(movedOriginalPath, tracked.NotUpscaledFullPath);
        Assert.Equal(
            Path.Combine(movedLibrary.UpscaledLibraryPath!, movedRelativePath),
            tracked.UpscaledFullPath
        );
        Assert.Equal(EntityState.Unchanged, db.Entry(tracked).State);
        Assert.Equal(EntityState.Unchanged, db.Entry(tracked.Manga).State);
        Assert.Equal(EntityState.Unchanged, db.Entry(tracked.Manga.Library).State);
        Assert.False(db.ChangeTracker.HasChanges());
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ReloadChapterGraphAsync_RepeatedCallsWithUnchangedState_AreIdempotentAndPublishNoMutation()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (Library library, int chapterId, _, _, string?[] roots) = await SeedAsync(ct);
        await using (ApplicationDbContext seedTitle = await _database.CreateContextAsync(ct))
        {
            int mangaId = await seedTitle
                .Chapters.Where(c => c.Id == chapterId)
                .Select(c => c.MangaId)
                .SingleAsync(ct);
            seedTitle.MangaAlternativeTitles.Add(
                new MangaAlternativeTitle { MangaId = mangaId, Title = "Alias" }
            );
            await seedTitle.SaveChangesAsync(ct);
        }

        long versionBefore = MutationGateTestSupport.Version(roots);
        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        Chapter tracked = await db
            .Chapters.Include(c => c.Manga)
                .ThenInclude(m => m.Library)
            .FirstAsync(c => c.Id == chapterId, ct);

        Library? first = await OriginalArchiveProtectionPreflight.ReloadChapterGraphAsync(
            db,
            tracked,
            ct
        );
        Assert.NotNull(first);
        Assert.Equal(library.Id, first!.Id);
        Assert.Same(first, tracked.Manga.Library);
        Manga mangaAfterFirst = tracked.Manga;
        Assert.Contains(tracked.Manga.OtherTitles, title => title.Title == "Alias");

        Library? second = await OriginalArchiveProtectionPreflight.ReloadChapterGraphAsync(
            db,
            tracked,
            ct
        );

        // Idempotent for the tracked graph and ChangeTracker, with no mutation publication.
        Assert.NotNull(second);
        Assert.Same(first, second);
        Assert.Same(mangaAfterFirst, tracked.Manga);
        Assert.Same(second, tracked.Manga.Library);
        MangaAlternativeTitle alias = Assert.Single(tracked.Manga.OtherTitles, title =>
            title.Title == "Alias"
        );
        Assert.Equal(EntityState.Unchanged, db.Entry(alias).State);
        Assert.Equal(EntityState.Unchanged, db.Entry(tracked).State);
        Assert.Equal(EntityState.Unchanged, db.Entry(tracked.Manga).State);
        Assert.Equal(EntityState.Unchanged, db.Entry(tracked.Manga.Library).State);
        Assert.False(db.ChangeTracker.HasChanges());
        Assert.All(db.ChangeTracker.Entries(), entry =>
            Assert.Equal(EntityState.Unchanged, entry.State)
        );
        Assert.Equal(versionBefore, MutationGateTestSupport.Version(roots));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ReloadChapterGraphAsync_WhenChapterRowIsMissing_ReturnsNull()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (_, int chapterId, _, _, string?[] roots) = await SeedAsync(ct);
        long versionBefore = MutationGateTestSupport.Version(roots);
        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        Chapter tracked = await db
            .Chapters.Include(c => c.Manga)
                .ThenInclude(m => m.Library)
            .FirstAsync(c => c.Id == chapterId, ct);

        await using (ApplicationDbContext update = await _database.CreateContextAsync(ct))
        {
            Chapter toDelete = await update.Chapters.FirstAsync(c => c.Id == chapterId, ct);
            update.Chapters.Remove(toDelete);
            await update.SaveChangesAsync(ct);
        }

        Library? resolved = await OriginalArchiveProtectionPreflight.ReloadChapterGraphAsync(
            db,
            tracked,
            ct
        );

        Assert.Null(resolved);
        Assert.False(db.ChangeTracker.HasChanges());
        Assert.All(db.ChangeTracker.Entries(), entry =>
            Assert.Equal(EntityState.Unchanged, entry.State)
        );
        Assert.Equal(versionBefore, MutationGateTestSupport.Version(roots));

        // A repeated call on the already-missing row stays a clean null, adding no pending writes.
        Assert.Null(
            await OriginalArchiveProtectionPreflight.ReloadChapterGraphAsync(db, tracked, ct)
        );
        Assert.False(db.ChangeTracker.HasChanges());
        Assert.All(db.ChangeTracker.Entries(), entry =>
            Assert.Equal(EntityState.Unchanged, entry.State)
        );
        Assert.Equal(versionBefore, MutationGateTestSupport.Version(roots));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task EvaluateAsync_WhenChapterMovesToAnotherLibraryDuringIndexLoad_ReloadsGraphAndRetriesWithNewRoots()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (Library originalLibrary, int chapterId, _, _, string?[] originalRoots) = await SeedAsync(
            ct
        );
        (Library movedLibrary, int otherChapterId, _, _, string?[] movedRoots) =
            await SeedAdditionalLibraryAsync("fk-moved-library", ct);
        const string movedRelativePath = "Moved/Ch1.cbz";
        string movedOriginalPath = Path.Combine(movedRoots[0]!, movedRelativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(movedOriginalPath)!);
        await File.WriteAllBytesAsync(movedOriginalPath, "moved"u8.ToArray(), ct);

        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        Chapter tracked = await db
            .Chapters.Include(c => c.Manga)
                .ThenInclude(m => m.Library)
            .FirstAsync(c => c.Id == chapterId, ct);
        int targetMangaId = await db
            .Chapters.Where(c => c.Id == otherChapterId)
            .Select(c => c.MangaId)
            .FirstAsync(ct);

        int hookCalls = 0;
        int resolveCalls = 0;
        int evaluateCalls = 0;
        OriginalArchiveIndex.SetAfterMutationStampCapturedHookForTests(db, () =>
        {
            if (Interlocked.Increment(ref hookCalls) != 1)
            {
                return;
            }

            using ApplicationDbContext update = _database.CreateContext();
            Chapter moved = update.Chapters.First(c => c.Id == chapterId);
            moved.MangaId = targetMangaId;
            moved.RelativePath = movedRelativePath;
            moved.FileName = "Ch1.cbz";
            update.SaveChanges();
            LibraryArchiveMutationGate.MarkLibraryMutated(originalRoots);
        });
        try
        {
            OriginalArchivePreflightEvaluation<int> evaluation =
                await OriginalArchiveProtectionPreflight.EvaluateAsync(
                    db,
                    async token =>
                    {
                        Interlocked.Increment(ref resolveCalls);
                        return await OriginalArchiveProtectionPreflight.ReloadChapterGraphAsync(
                            db,
                            tracked,
                            token
                        );
                    },
                    NullLogger.Instance,
                    (index, refreshedLibrary, token) =>
                    {
                        token.ThrowIfCancellationRequested();
                        Assert.Equal(movedLibrary.Id, refreshedLibrary.Id);
                        Assert.Equal(movedLibrary.Id, tracked.Manga.Library.Id);
                        Assert.Equal(movedRelativePath, tracked.RelativePath);
                        Assert.Equal(movedOriginalPath, tracked.NotUpscaledFullPath);
                        ArchiveDecision decision = index.Evaluate(
                            tracked.NotUpscaledFullPath,
                            tracked.Id,
                            operationTargetsOwnOriginal: true,
                            NullLogger.Instance
                        );
                        Assert.Equal(ArchiveMutationDecision.Proceed, decision.Action);
                        return Task.FromResult(Interlocked.Increment(ref evaluateCalls));
                    },
                    ct
                );

            Assert.True(evaluation.Succeeded, evaluation.RefusalReason);
            Assert.Equal(1, evaluation.Value);
            Assert.Equal(1, evaluateCalls);
            Assert.Equal(3, resolveCalls);
            Assert.Equal(2, hookCalls);
            Assert.NotNull(evaluation.Index);
            Assert.Equal(movedLibrary.Id, Assert.Single(evaluation.Indexes).Key);
            Assert.Equal(movedLibrary.Id, tracked.Manga.Library.Id);
            Assert.NotEqual(originalLibrary.Id, tracked.Manga.Library.Id);
            Assert.False(
                LibraryArchiveMutationGate.IsTracked(originalLibrary.NotUpscaledLibraryPath)
            );
            Assert.False(LibraryArchiveMutationGate.IsTracked(movedLibrary.NotUpscaledLibraryPath));
        }
        finally
        {
            OriginalArchiveIndex.SetAfterMutationStampCapturedHookForTests(db, null);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task EvaluateAsync_WhenTrackedLibraryRootsChangeDuringEvaluate_RetriesAndSucceedsWithCurrentRoots()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (Library library, _, _, _, _) = await SeedAsync(ct);
        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        Library tracked = await db.Libraries.FirstAsync(l => l.Id == library.Id, ct);
        string notRoot = Path.Combine(_tempRoot, "fresh-roots-not");
        string upscaledRoot = Path.Combine(_tempRoot, "fresh-roots-up");
        Directory.CreateDirectory(notRoot);
        Directory.CreateDirectory(upscaledRoot);
        int evaluateCalls = 0;
        int resolveCalls = 0;

        OriginalArchivePreflightEvaluation<int> evaluation =
            await OriginalArchiveProtectionPreflight.EvaluateAsync(
                db,
                _ =>
                {
                    Interlocked.Increment(ref resolveCalls);
                    return Task.FromResult<Library?>(tracked);
                },
                NullLogger.Instance,
                (_, refreshedLibrary, _) =>
                {
                    if (Interlocked.Increment(ref evaluateCalls) == 1)
                    {
                        using ApplicationDbContext update = _database.CreateContext();
                        Library row = update.Libraries.First(l => l.Id == library.Id);
                        row.NotUpscaledLibraryPath = notRoot;
                        row.UpscaledLibraryPath = upscaledRoot;
                        update.SaveChanges();
                    }

                    return Task.FromResult(evaluateCalls);
                },
                ct
            );

        Assert.True(evaluation.Succeeded, evaluation.RefusalReason);
        Assert.Equal(2, evaluateCalls);
        Assert.Equal(4, resolveCalls);
        Assert.Equal(2, evaluation.Value);
        Assert.Equal(notRoot, tracked.NotUpscaledLibraryPath);
        Assert.Equal(upscaledRoot, tracked.UpscaledLibraryPath);
        Assert.NotNull(evaluation.Index);
        Assert.Contains(notRoot, evaluation.Index!.CapturedLibraryRoots);
        Assert.False(LibraryArchiveMutationGate.IsTracked(notRoot));
        Assert.False(LibraryArchiveMutationGate.IsTracked(upscaledRoot));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task EvaluateAsync_WhenEveryAttemptChangesLibraryRoots_FailsClosedWithCanonicalStaleReason()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (Library library, _, _, _, _) = await SeedAsync(ct);
        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        Library tracked = await db.Libraries.FirstAsync(l => l.Id == library.Id, ct);
        int evaluateCalls = 0;

        OriginalArchivePreflightEvaluation<int> evaluation =
            await OriginalArchiveProtectionPreflight.EvaluateAsync(
                db,
                _ => Task.FromResult<Library?>(tracked),
                NullLogger.Instance,
                (_, _, _) =>
                {
                    int call = Interlocked.Increment(ref evaluateCalls);
                    string notRoot = Path.Combine(_tempRoot, $"changing-{call}-not");
                    string upscaledRoot = Path.Combine(_tempRoot, $"changing-{call}-up");
                    Directory.CreateDirectory(notRoot);
                    Directory.CreateDirectory(upscaledRoot);
                    using ApplicationDbContext update = _database.CreateContext();
                    Library row = update.Libraries.First(l => l.Id == library.Id);
                    row.NotUpscaledLibraryPath = notRoot;
                    row.UpscaledLibraryPath = upscaledRoot;
                    update.SaveChanges();
                    return Task.FromResult(call);
                },
                ct
            );

        Assert.False(evaluation.Succeeded);
        Assert.Equal(LibraryMutationStamp.StaleLibraryMutationReason, evaluation.RefusalReason);
        Assert.Equal(
            OriginalArchiveProtectionPreflight.MaxLoadAttempts
                + OriginalArchiveProtectionPreflight.MaxLeasedAttempts,
            evaluateCalls
        );
        Assert.Empty(evaluation.Indexes);
        Assert.Null(evaluation.Index);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task EvaluateManyAsync_WhenTrackedLibraryRootsChangeDuringEvaluate_RetriesAndSucceedsWithCurrentRoots()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (Library library1, _, _, _, _) = await SeedAsync(ct);
        (Library library2, _, _, _, _) = await SeedAdditionalLibraryAsync("many-roots-change", ct);
        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        Library tracked1 = await db.Libraries.FirstAsync(l => l.Id == library1.Id, ct);
        Library tracked2 = await db.Libraries.FirstAsync(l => l.Id == library2.Id, ct);
        Library[] libraries = [tracked1, tracked2];
        string notRoot = Path.Combine(_tempRoot, "many-fresh-not");
        string upscaledRoot = Path.Combine(_tempRoot, "many-fresh-up");
        Directory.CreateDirectory(notRoot);
        Directory.CreateDirectory(upscaledRoot);
        int evaluateCalls = 0;

        OriginalArchivePreflightEvaluation<int> evaluation =
            await OriginalArchiveProtectionPreflight.EvaluateManyAsync(
                db,
                _ => Task.FromResult<IReadOnlyCollection<Library>>(libraries),
                NullLogger.Instance,
                (indexes, _) =>
                {
                    if (Interlocked.Increment(ref evaluateCalls) == 1)
                    {
                        using ApplicationDbContext update = _database.CreateContext();
                        Library row = update.Libraries.First(l => l.Id == library2.Id);
                        row.NotUpscaledLibraryPath = notRoot;
                        row.UpscaledLibraryPath = upscaledRoot;
                        update.SaveChanges();
                    }

                    Assert.Equal(2, indexes.Count);
                    return Task.FromResult(evaluateCalls);
                },
                ct
            );

        Assert.True(evaluation.Succeeded, evaluation.RefusalReason);
        Assert.Equal(2, evaluateCalls);
        Assert.Equal(2, evaluation.Value);
        Assert.Equal(2, evaluation.Indexes.Count);
        Assert.Equal(notRoot, tracked2.NotUpscaledLibraryPath);
        Assert.Equal(upscaledRoot, tracked2.UpscaledLibraryPath);
        Assert.Contains(notRoot, evaluation.Indexes[library2.Id].CapturedLibraryRoots);
        Assert.Empty(evaluation.FailedLibraries);
        Assert.False(LibraryArchiveMutationGate.IsTracked(notRoot));
        Assert.False(LibraryArchiveMutationGate.IsTracked(upscaledRoot));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task EvaluateAsync_WhenRowPathChangesBeforeStampCapture_SecondResolveRefreshesRowsAndEvaluatesCurrentIndex()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (Library library, int chapterId, _, _, string?[] roots) = await SeedAsync(ct);
        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        Chapter trackedChapter = await db
            .Chapters.Include(c => c.Manga)
                .ThenInclude(m => m.Library)
            .FirstAsync(c => c.Id == chapterId, ct);
        const string newRelativePath = "Series/Moved.cbz";
        const string newFileName = "Moved.cbz";
        string newPath = Path.Combine(roots[0]!, newRelativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(newPath)!);
        await File.WriteAllBytesAsync(newPath, "moved"u8.ToArray(), ct);

        int hookCalls = 0;
        int resolveCalls = 0;
        int evaluateCalls = 0;
        OriginalArchiveIndex.SetBeforeMutationStampCapturedHookForTests(db, () =>
        {
            if (Interlocked.Increment(ref hookCalls) != 1)
            {
                return;
            }

            using ApplicationDbContext update = _database.CreateContext();
            Chapter row = update.Chapters.First(c => c.Id == chapterId);
            row.RelativePath = newRelativePath;
            row.FileName = newFileName;
            update.SaveChanges();
            LibraryArchiveMutationGate.MarkLibraryMutated(roots);
        });
        try
        {
            OriginalArchivePreflightEvaluation<int> evaluation =
                await OriginalArchiveProtectionPreflight.EvaluateAsync(
                    db,
                    async token =>
                    {
                        Interlocked.Increment(ref resolveCalls);
                        return await OriginalArchiveProtectionPreflight.ReloadChapterGraphAsync(
                            db,
                            trackedChapter,
                            token
                        );
                    },
                    NullLogger.Instance,
                    (index, refreshedLibrary, token) =>
                    {
                        token.ThrowIfCancellationRequested();
                        Assert.Equal(library.Id, refreshedLibrary.Id);
                        Assert.Equal(newRelativePath, trackedChapter.RelativePath);
                        Assert.Equal(newFileName, trackedChapter.FileName);
                        Assert.Equal(newPath, trackedChapter.NotUpscaledFullPath);
                        ArchiveDecision decision = index.Evaluate(
                            trackedChapter.NotUpscaledFullPath,
                            trackedChapter.Id,
                            operationTargetsOwnOriginal: true,
                            NullLogger.Instance
                        );
                        Assert.Equal(ArchiveMutationDecision.Proceed, decision.Action);
                        return Task.FromResult(Interlocked.Increment(ref evaluateCalls));
                    },
                    ct
                );

            Assert.True(evaluation.Succeeded, evaluation.RefusalReason);
            Assert.Equal(1, evaluation.Value);
            Assert.Equal(1, hookCalls);
            Assert.Equal(2, resolveCalls);
            Assert.Equal(1, evaluateCalls);
            Assert.NotNull(evaluation.Index);
            Assert.False(evaluation.Index!.IsStale);
            Assert.Null(evaluation.Index.GetMutationStaleReason());
            Assert.Equal(library.Id, Assert.Single(evaluation.Indexes).Key);
            Assert.Contains(roots[0]!, evaluation.Index.CapturedLibraryRoots);
        }
        finally
        {
            OriginalArchiveIndex.SetBeforeMutationStampCapturedHookForTests(db, null);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task EvaluateAsync_WhenRootsChangeBeforeCaptureEveryAttempt_FailsClosedWithCanonicalStaleReason()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (Library library, int chapterId, _, _, _) = await SeedAsync(ct);
        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        Chapter trackedChapter = await db
            .Chapters.Include(c => c.Manga)
                .ThenInclude(m => m.Library)
            .FirstAsync(c => c.Id == chapterId, ct);

        int hookCalls = 0;
        int resolveCalls = 0;
        int evaluateCalls = 0;
        OriginalArchiveIndex.SetBeforeMutationStampCapturedHookForTests(db, () =>
        {
            int call = Interlocked.Increment(ref hookCalls);
            string notRoot = Path.Combine(_tempRoot, $"every-attempt-not-{call}");
            string upscaledRoot = Path.Combine(_tempRoot, $"every-attempt-up-{call}");
            Directory.CreateDirectory(notRoot);
            Directory.CreateDirectory(upscaledRoot);
            using ApplicationDbContext update = _database.CreateContext();
            Library row = update.Libraries.First(l => l.Id == library.Id);
            row.NotUpscaledLibraryPath = notRoot;
            row.UpscaledLibraryPath = upscaledRoot;
            update.SaveChanges();
        });
        try
        {
            OriginalArchivePreflightEvaluation<int> evaluation =
                await OriginalArchiveProtectionPreflight.EvaluateAsync(
                    db,
                    async token =>
                    {
                        Interlocked.Increment(ref resolveCalls);
                        return await OriginalArchiveProtectionPreflight.ReloadChapterGraphAsync(
                            db,
                            trackedChapter,
                            token
                        );
                    },
                    NullLogger.Instance,
                    (_, _, _) =>
                    {
                        Interlocked.Increment(ref evaluateCalls);
                        return Task.FromResult(1);
                    },
                    ct
                );

            Assert.False(evaluation.Succeeded);
            Assert.Equal(LibraryMutationStamp.StaleLibraryMutationReason, evaluation.RefusalReason);
            Assert.Equal(
                OriginalArchiveProtectionPreflight.MaxLoadAttempts
                    + OriginalArchiveProtectionPreflight.MaxLeasedAttempts,
                hookCalls
            );
            Assert.Equal(
                (
                    OriginalArchiveProtectionPreflight.MaxLoadAttempts
                    + OriginalArchiveProtectionPreflight.MaxLeasedAttempts
                ) * 2,
                resolveCalls
            );
            Assert.Equal(0, evaluateCalls);
            Assert.Empty(evaluation.Indexes);
            Assert.Null(evaluation.Index);
        }
        finally
        {
            OriginalArchiveIndex.SetBeforeMutationStampCapturedHookForTests(db, null);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task EvaluateAsync_WhenResolveReturnsDifferentLibraryOnSecondCall_RetriesWithCurrentLibrary()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (Library libraryA, _, _, _, _) = await SeedAsync(ct);
        (Library libraryB, _, _, _, string?[] rootsB) = await SeedAdditionalLibraryAsync(
            "second-resolve-library",
            ct
        );
        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        int resolveCalls = 0;
        int evaluateCalls = 0;
        OriginalArchivePreflightEvaluation<int> evaluation =
            await OriginalArchiveProtectionPreflight.EvaluateAsync(
                db,
                _ =>
                {
                    int call = Interlocked.Increment(ref resolveCalls);
                    return Task.FromResult<Library?>(call == 1 ? libraryA : libraryB);
                },
                NullLogger.Instance,
                (index, refreshedLibrary, _) =>
                {
                    Assert.Equal(libraryB.Id, refreshedLibrary.Id);
                    Assert.Null(index.GetMutationStaleReason());
                    return Task.FromResult(Interlocked.Increment(ref evaluateCalls));
                },
                ct
            );

        Assert.True(evaluation.Succeeded, evaluation.RefusalReason);
        Assert.Equal(1, evaluation.Value);
        Assert.Equal(4, resolveCalls);
        Assert.Equal(1, evaluateCalls);
        Assert.Equal(libraryB.Id, Assert.Single(evaluation.Indexes).Key);
        Assert.NotNull(evaluation.Index);
        Assert.False(evaluation.Index!.IsStale);
        Assert.Contains(rootsB[0]!, evaluation.Index.CapturedLibraryRoots);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task EvaluateAsync_WhenResolveReturnsChangedRootSetOnSecondCall_FailsClosedWithCanonicalStaleReason()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (Library library, _, _, _, _) = await SeedAsync(ct);
        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        string alternateNotRoot = Path.Combine(_tempRoot, "second-resolve-not");
        string alternateUpscaledRoot = Path.Combine(_tempRoot, "second-resolve-up");
        Directory.CreateDirectory(alternateNotRoot);
        Directory.CreateDirectory(alternateUpscaledRoot);
        var alternateLibrary = new Library
        {
            Id = library.Id,
            Name = library.Name,
            NotUpscaledLibraryPath = alternateNotRoot,
            UpscaledLibraryPath = alternateUpscaledRoot,
        };
        int resolveCalls = 0;
        int evaluateCalls = 0;
        OriginalArchivePreflightEvaluation<int> evaluation =
            await OriginalArchiveProtectionPreflight.EvaluateAsync(
                db,
                _ =>
                {
                    int call = Interlocked.Increment(ref resolveCalls);
                    return Task.FromResult<Library?>(call % 2 == 1 ? library : alternateLibrary);
                },
                NullLogger.Instance,
                (_, _, _) =>
                {
                    Interlocked.Increment(ref evaluateCalls);
                    return Task.FromResult(1);
                },
                ct
            );

        Assert.False(evaluation.Succeeded);
        Assert.Equal(LibraryMutationStamp.StaleLibraryMutationReason, evaluation.RefusalReason);
        Assert.Equal(
            (
                OriginalArchiveProtectionPreflight.MaxLoadAttempts
                + OriginalArchiveProtectionPreflight.MaxLeasedAttempts
            ) * 2,
            resolveCalls
        );
        Assert.Equal(0, evaluateCalls);
        Assert.Empty(evaluation.Indexes);
        Assert.Null(evaluation.Index);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task EvaluateManyAsync_WhenRowPathChangesBeforeStampCapture_SecondResolveRefreshesRowsAndEvaluatesCurrentIndexes()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (Library library1, int chapterId1, _, _, string?[] roots1) = await SeedAsync(ct);
        (Library library2, int chapterId2, _, _, string?[] roots2) =
            await SeedAdditionalLibraryAsync("many-refresh-library", ct);
        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        Chapter tracked1 = await db
            .Chapters.Include(c => c.Manga)
                .ThenInclude(m => m.Library)
            .FirstAsync(c => c.Id == chapterId1, ct);
        Chapter tracked2 = await db
            .Chapters.Include(c => c.Manga)
                .ThenInclude(m => m.Library)
            .FirstAsync(c => c.Id == chapterId2, ct);
        const string newRelativePath = "Series/Moved.cbz";
        const string newFileName = "Moved.cbz";
        string newPath = Path.Combine(roots1[0]!, newRelativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(newPath)!);
        await File.WriteAllBytesAsync(newPath, "moved"u8.ToArray(), ct);

        int hookCalls = 0;
        int mutationCalls = 0;
        int resolveCalls = 0;
        int evaluateCalls = 0;
        OriginalArchiveIndex.SetBeforeMutationStampCapturedHookForTests(db, () =>
        {
            if (Interlocked.Increment(ref hookCalls) != 1)
            {
                return;
            }

            Interlocked.Increment(ref mutationCalls);
            using ApplicationDbContext update = _database.CreateContext();
            Chapter row = update.Chapters.First(c => c.Id == chapterId1);
            row.RelativePath = newRelativePath;
            row.FileName = newFileName;
            update.SaveChanges();
            LibraryArchiveMutationGate.MarkLibraryMutated(roots1);
        });
        try
        {
            OriginalArchivePreflightEvaluation<int> evaluation =
                await OriginalArchiveProtectionPreflight.EvaluateManyAsync(
                    db,
                    async token =>
                    {
                        Interlocked.Increment(ref resolveCalls);
                        Library? resolved1 =
                            await OriginalArchiveProtectionPreflight.ReloadChapterGraphAsync(
                                db,
                                tracked1,
                                token
                            );
                        Library? resolved2 =
                            await OriginalArchiveProtectionPreflight.ReloadChapterGraphAsync(
                                db,
                                tracked2,
                                token
                            );
                        return new[] { resolved1!, resolved2! };
                    },
                    NullLogger.Instance,
                    (indexes, token) =>
                    {
                        token.ThrowIfCancellationRequested();
                        Assert.Equal(newRelativePath, tracked1.RelativePath);
                        Assert.Equal(newFileName, tracked1.FileName);
                        Assert.Equal(newPath, tracked1.NotUpscaledFullPath);
                        ArchiveDecision decision = indexes[library1.Id]
                            .Evaluate(
                                tracked1.NotUpscaledFullPath,
                                tracked1.Id,
                                operationTargetsOwnOriginal: true,
                                NullLogger.Instance
                            );
                        Assert.Equal(ArchiveMutationDecision.Proceed, decision.Action);
                        Assert.Null(indexes[library2.Id].GetMutationStaleReason());
                        return Task.FromResult(Interlocked.Increment(ref evaluateCalls));
                    },
                    ct
                );

            Assert.True(evaluation.Succeeded, evaluation.RefusalReason);
            Assert.Equal(1, evaluation.Value);
            Assert.Equal(2, hookCalls);
            Assert.Equal(1, mutationCalls);
            Assert.Equal(2, resolveCalls);
            Assert.Equal(1, evaluateCalls);
            Assert.Equal(2, evaluation.Indexes.Count);
            Assert.Contains(roots1[0]!, evaluation.Indexes[library1.Id].CapturedLibraryRoots);
            Assert.Contains(roots2[0]!, evaluation.Indexes[library2.Id].CapturedLibraryRoots);
        }
        finally
        {
            OriginalArchiveIndex.SetBeforeMutationStampCapturedHookForTests(db, null);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task EvaluateManyAsync_WhenRootsChangeBeforeCaptureEveryAttempt_FailsClosedWithCanonicalStaleReason()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (Library library1, int chapterId1, _, _, _) = await SeedAsync(ct);
        (Library library2, int chapterId2, _, _, _) = await SeedAdditionalLibraryAsync(
            "many-changing-roots",
            ct
        );
        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        Chapter tracked1 = await db
            .Chapters.Include(c => c.Manga)
                .ThenInclude(m => m.Library)
            .FirstAsync(c => c.Id == chapterId1, ct);
        Chapter tracked2 = await db
            .Chapters.Include(c => c.Manga)
                .ThenInclude(m => m.Library)
            .FirstAsync(c => c.Id == chapterId2, ct);

        int hookCalls = 0;
        int resolveCalls = 0;
        int evaluateCalls = 0;
        OriginalArchiveIndex.SetBeforeMutationStampCapturedHookForTests(db, () =>
        {
            int call = Interlocked.Increment(ref hookCalls);
            if (call % 2 != 1)
            {
                return;
            }

            string notRoot = Path.Combine(_tempRoot, $"many-change-not-{call}");
            string upscaledRoot = Path.Combine(_tempRoot, $"many-change-up-{call}");
            Directory.CreateDirectory(notRoot);
            Directory.CreateDirectory(upscaledRoot);
            using ApplicationDbContext update = _database.CreateContext();
            Library row = update.Libraries.First(l => l.Id == library2.Id);
            row.NotUpscaledLibraryPath = notRoot;
            row.UpscaledLibraryPath = upscaledRoot;
            update.SaveChanges();
        });
        try
        {
            OriginalArchivePreflightEvaluation<int> evaluation =
                await OriginalArchiveProtectionPreflight.EvaluateManyAsync(
                    db,
                    async token =>
                    {
                        Interlocked.Increment(ref resolveCalls);
                        Library? resolved1 =
                            await OriginalArchiveProtectionPreflight.ReloadChapterGraphAsync(
                                db,
                                tracked1,
                                token
                            );
                        Library? resolved2 =
                            await OriginalArchiveProtectionPreflight.ReloadChapterGraphAsync(
                                db,
                                tracked2,
                                token
                            );
                        return new[] { resolved1!, resolved2! };
                    },
                    NullLogger.Instance,
                    (_, _) =>
                    {
                        Interlocked.Increment(ref evaluateCalls);
                        return Task.FromResult(1);
                    },
                    ct
                );

            Assert.False(evaluation.Succeeded);
            Assert.Equal(LibraryMutationStamp.StaleLibraryMutationReason, evaluation.RefusalReason);
            Assert.Equal(
                (
                    OriginalArchiveProtectionPreflight.MaxLoadAttempts
                    + OriginalArchiveProtectionPreflight.MaxLeasedAttempts
                ) * 2,
                hookCalls
            );
            Assert.Equal(
                (
                    OriginalArchiveProtectionPreflight.MaxLoadAttempts
                    + OriginalArchiveProtectionPreflight.MaxLeasedAttempts
                ) * 2,
                resolveCalls
            );
            Assert.Equal(0, evaluateCalls);
            Assert.Empty(evaluation.Indexes);
            Assert.Null(evaluation.Index);
            Assert.Equal(2, evaluation.FailedLibraries.Count);
            Assert.All(evaluation.FailedLibraries.Values, reason =>
                Assert.Equal(LibraryMutationStamp.StaleLibraryMutationReason, reason)
            );
        }
        finally
        {
            OriginalArchiveIndex.SetBeforeMutationStampCapturedHookForTests(db, null);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task EvaluateManyAsync_WhenResolveReturnsDifferentLibrarySetOnSecondCall_RetriesAndReturnsCurrentIndexes()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (Library library1, _, _, _, _) = await SeedAsync(ct);
        (Library library2, _, _, _, _) = await SeedAdditionalLibraryAsync("many-set-change", ct);
        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        int resolveCalls = 0;
        int evaluateCalls = 0;
        OriginalArchivePreflightEvaluation<int> evaluation =
            await OriginalArchiveProtectionPreflight.EvaluateManyAsync(
                db,
                _ =>
                {
                    int call = Interlocked.Increment(ref resolveCalls);
                    IReadOnlyCollection<Library> libraries =
                        call == 2 ? new[] { library1 } : new[] { library1, library2 };
                    return Task.FromResult(libraries);
                },
                NullLogger.Instance,
                (indexes, _) =>
                {
                    Assert.Equal(2, indexes.Count);
                    Assert.Null(indexes[library1.Id].GetMutationStaleReason());
                    Assert.Null(indexes[library2.Id].GetMutationStaleReason());
                    return Task.FromResult(Interlocked.Increment(ref evaluateCalls));
                },
                ct
            );

        Assert.True(evaluation.Succeeded, evaluation.RefusalReason);
        Assert.Equal(1, evaluation.Value);
        Assert.Equal(4, resolveCalls);
        Assert.Equal(1, evaluateCalls);
        Assert.Equal(2, evaluation.Indexes.Count);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait("Category", "Integration")]
    public async Task EvaluateManyAsync_WhenSecondResolveReturnsNullOrEmpty_RetriesAndFailsClosedWithCanonicalStaleReason(
        bool returnNull
    )
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (Library library1, _, _, _, _) = await SeedAsync(ct);
        (Library library2, _, _, _, _) = await SeedAdditionalLibraryAsync(
            "many-second-resolve-missing",
            ct
        );
        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        Library[] libraries = [library1, library2];
        int resolveCalls = 0;
        int evaluateCalls = 0;
        OriginalArchivePreflightEvaluation<int> evaluation =
            await OriginalArchiveProtectionPreflight.EvaluateManyAsync(
                db,
                _ =>
                {
                    int call = Interlocked.Increment(ref resolveCalls);
                    if (call % 2 == 0)
                    {
                        IReadOnlyCollection<Library> missing = returnNull
                            ? null!
                            : Array.Empty<Library>();
                        return Task.FromResult(missing);
                    }

                    return Task.FromResult<IReadOnlyCollection<Library>>(libraries);
                },
                NullLogger.Instance,
                (_, _) =>
                {
                    Interlocked.Increment(ref evaluateCalls);
                    return Task.FromResult(1);
                },
                ct
            );

        Assert.False(evaluation.Succeeded);
        Assert.Equal(LibraryMutationStamp.StaleLibraryMutationReason, evaluation.RefusalReason);
        Assert.Equal(
            (
                OriginalArchiveProtectionPreflight.MaxLoadAttempts
                + OriginalArchiveProtectionPreflight.MaxLeasedAttempts
            ) * 2,
            resolveCalls
        );
        Assert.Equal(0, evaluateCalls);
        Assert.Empty(evaluation.Indexes);
        Assert.Null(evaluation.Index);
        Assert.Equal(2, evaluation.FailedLibraries.Count);
        Assert.Equal(
            LibraryMutationStamp.StaleLibraryMutationReason,
            evaluation.FailedLibraries[library1.Id]
        );
        Assert.Equal(
            LibraryMutationStamp.StaleLibraryMutationReason,
            evaluation.FailedLibraries[library2.Id]
        );
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task EvaluateAsync_WhenOptimisticAttemptsLoseToGatedMutations_FallsBackToSharedReadLeaseAndSucceeds()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (Library library, _, _, _, string?[] roots) = await SeedAsync(ct);
        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        int hookCalls = 0;
        int evaluateCalls = 0;
        bool writerBlockedDuringFallback = false;
        OriginalArchiveIndex.SetAfterMutationStampCapturedHookForTests(db, () =>
        {
            int call = Interlocked.Increment(ref hookCalls);
            using LibraryMutationBatch? batch = LibraryArchiveMutationGate.TryAcquireBatch(roots);
            if (call <= OriginalArchiveProtectionPreflight.MaxLoadAttempts)
            {
                Assert.NotNull(batch);
                batch!.MarkMutationStarting();
            }
            else
            {
                writerBlockedDuringFallback = batch is null;
            }
        });
        try
        {
            OriginalArchivePreflightEvaluation<int> evaluation =
                await OriginalArchiveProtectionPreflight.EvaluateAsync(
                    db,
                    _ => Task.FromResult<Library?>(library),
                    NullLogger.Instance,
                    (index, _, _) =>
                    {
                        Assert.Null(index.GetMutationStaleReason());
                        return Task.FromResult(Interlocked.Increment(ref evaluateCalls));
                    },
                    ct
                );

            Assert.True(evaluation.Succeeded, evaluation.RefusalReason);
            Assert.Equal(1, evaluation.Value);
            Assert.Equal(OriginalArchiveProtectionPreflight.MaxLoadAttempts + 1, hookCalls);
            Assert.Equal(1, evaluateCalls);
            Assert.True(
                writerBlockedDuringFallback,
                "shared read-lease fallback must block gated writers while loading the index"
            );
            Assert.False(LibraryArchiveMutationGate.IsTracked(library.NotUpscaledLibraryPath));
            Assert.False(LibraryArchiveMutationGate.IsTracked(library.UpscaledLibraryPath));
        }
        finally
        {
            OriginalArchiveIndex.SetAfterMutationStampCapturedHookForTests(db, null);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task EvaluateManyAsync_WhenOptimisticAttemptsLoseToGatedMutations_FallsBackToSharedReadLeaseAndSucceeds()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (Library library1, _, _, _, string?[] roots1) = await SeedAsync(ct);
        (Library library2, _, _, _, string?[] roots2) = await SeedAdditionalLibraryAsync(
            "many-leased-fallback",
            ct
        );
        string?[] allRoots = [.. roots1, .. roots2];
        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        Library[] libraries = [library1, library2];
        int hookCalls = 0;
        int evaluateCalls = 0;
        bool writerBlockedDuringFallback = false;
        OriginalArchiveIndex.SetAfterMutationStampCapturedHookForTests(db, () =>
        {
            int call = Interlocked.Increment(ref hookCalls);
            using LibraryMutationBatch? batch = LibraryArchiveMutationGate.TryAcquireBatch(
                allRoots
            );
            if (call <= OriginalArchiveProtectionPreflight.MaxLoadAttempts * libraries.Length)
            {
                if (batch is not null)
                {
                    batch.MarkMutationStarting();
                }
            }
            else
            {
                writerBlockedDuringFallback = batch is null;
            }
        });
        try
        {
            OriginalArchivePreflightEvaluation<int> evaluation =
                await OriginalArchiveProtectionPreflight.EvaluateManyAsync(
                    db,
                    _ => Task.FromResult<IReadOnlyCollection<Library>>(libraries),
                    NullLogger.Instance,
                    (indexes, _) =>
                    {
                        Assert.Equal(2, indexes.Count);
                        Assert.Null(indexes[library1.Id].GetMutationStaleReason());
                        Assert.Null(indexes[library2.Id].GetMutationStaleReason());
                        return Task.FromResult(Interlocked.Increment(ref evaluateCalls));
                    },
                    ct
                );

            Assert.True(evaluation.Succeeded, evaluation.RefusalReason);
            Assert.Equal(1, evaluation.Value);
            Assert.Equal(
                (OriginalArchiveProtectionPreflight.MaxLoadAttempts + 1) * libraries.Length,
                hookCalls
            );
            Assert.Equal(1, evaluateCalls);
            Assert.True(
                writerBlockedDuringFallback,
                "shared read-lease fallback must block gated writers while loading the indexes"
            );
            Assert.False(LibraryArchiveMutationGate.IsTracked(library1.NotUpscaledLibraryPath));
            Assert.False(LibraryArchiveMutationGate.IsTracked(library2.UpscaledLibraryPath));
        }
        finally
        {
            OriginalArchiveIndex.SetAfterMutationStampCapturedHookForTests(db, null);
        }
    }

    private async Task<(
        Library Library,
        int ChapterId,
        string OriginalPath,
        string UpscaledDistinctPath,
        string?[] Roots
    )> SeedAsync(CancellationToken cancellationToken)
    {
        string notRoot = Path.Combine(_tempRoot, "not");
        string upscaledRoot = Path.Combine(_tempRoot, "up");
        Directory.CreateDirectory(notRoot);
        Directory.CreateDirectory(upscaledRoot);
        const string relativePath = "Series/Ch1.cbz";
        string originalPath = Path.Combine(notRoot, relativePath);
        string upscaledDistinctPath = Path.Combine(upscaledRoot, "Series", "Distinct.cbz");
        Directory.CreateDirectory(Path.GetDirectoryName(originalPath)!);
        Directory.CreateDirectory(Path.GetDirectoryName(upscaledDistinctPath)!);
        await File.WriteAllBytesAsync(originalPath, "original"u8.ToArray(), cancellationToken);
        await File.WriteAllBytesAsync(
            upscaledDistinctPath,
            "upscaled"u8.ToArray(),
            cancellationToken
        );

        await using ApplicationDbContext seed = await _database.CreateContextAsync(
            cancellationToken
        );
        var library = new Library
        {
            Name = "Library",
            NotUpscaledLibraryPath = notRoot,
            UpscaledLibraryPath = upscaledRoot,
        };
        var manga = new Manga { PrimaryTitle = "Series", Library = library };
        var chapter = new Chapter
        {
            Manga = manga,
            FileName = "Ch1.cbz",
            RelativePath = relativePath,
            IsUpscaled = false,
        };
        manga.Chapters.Add(chapter);
        library.MangaSeries.Add(manga);
        seed.Libraries.Add(library);
        await seed.SaveChangesAsync(cancellationToken);
        return (library, chapter.Id, originalPath, upscaledDistinctPath, [notRoot, upscaledRoot]);
    }

    private async Task<(
        Library Library,
        int ChapterId,
        string OriginalPath,
        string UpscaledDistinctPath,
        string?[] Roots
    )> SeedAdditionalLibraryAsync(string name, CancellationToken cancellationToken)
    {
        string notRoot = Path.Combine(_tempRoot, name + "-not");
        string upscaledRoot = Path.Combine(_tempRoot, name + "-up");
        Directory.CreateDirectory(notRoot);
        Directory.CreateDirectory(upscaledRoot);
        const string relativePath = "Series/Ch1.cbz";
        string originalPath = Path.Combine(notRoot, relativePath);
        string upscaledDistinctPath = Path.Combine(upscaledRoot, "Series", "Distinct.cbz");
        Directory.CreateDirectory(Path.GetDirectoryName(originalPath)!);
        Directory.CreateDirectory(Path.GetDirectoryName(upscaledDistinctPath)!);
        await File.WriteAllBytesAsync(originalPath, "original"u8.ToArray(), cancellationToken);
        await File.WriteAllBytesAsync(
            upscaledDistinctPath,
            "upscaled"u8.ToArray(),
            cancellationToken
        );

        await using ApplicationDbContext seed = await _database.CreateContextAsync(
            cancellationToken
        );
        var library = new Library
        {
            Name = name,
            NotUpscaledLibraryPath = notRoot,
            UpscaledLibraryPath = upscaledRoot,
        };
        var manga = new Manga { PrimaryTitle = name, Library = library };
        var chapter = new Chapter
        {
            Manga = manga,
            FileName = "Ch1.cbz",
            RelativePath = relativePath,
            IsUpscaled = false,
        };
        manga.Chapters.Add(chapter);
        library.MangaSeries.Add(manga);
        seed.Libraries.Add(library);
        await seed.SaveChangesAsync(cancellationToken);
        return (library, chapter.Id, originalPath, upscaledDistinctPath, [notRoot, upscaledRoot]);
    }
}
