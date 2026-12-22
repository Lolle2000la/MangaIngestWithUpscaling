using System.IO.Compression;
using MangaIngestWithUpscaling.Services.Upscaling;
using MangaIngestWithUpscaling.Shared.Configuration;
using MangaIngestWithUpscaling.Shared.Services.Upscaling;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NSubstitute;
using Xunit;

namespace MangaIngestWithUpscaling.Tests.Services.Upscaling;

public class PageStreamSpoolTests : IDisposable
{
    /// <summary>
    /// The spool's task key is deterministic (<c>server-{taskId}</c>), so every test gets its own
    /// spool parent: a shared default parent would let one test adopt — or collide on the lock of —
    /// another test's attempt for the same task id.
    /// </summary>
    private readonly string _spoolDirectory = Directory
        .CreateTempSubdirectory("page_stream_spool_tests")
        .FullName;

    private readonly PageStreamSpool _spool;

    public PageStreamSpoolTests()
    {
        _spool = CreateSpool();
    }

    private PageStreamSpool CreateSpool(string? maxSpoolBytesPerTask = null) =>
        new(
            Substitute.For<ILogger<PageStreamSpool>>(),
            Options.Create(
                new UpscalerConfig
                {
                    SpoolDirectory = _spoolDirectory,
                    MaxSpoolBytesPerTask = maxSpoolBytesPerTask,
                }
            )
        );

    public void Dispose()
    {
        _spool.ShutdownGracefully();
        try
        {
            if (Directory.Exists(_spoolDirectory))
            {
                Directory.Delete(_spoolDirectory, recursive: true);
            }
        }
        catch (IOException)
        {
            // Best-effort cleanup of the per-test temp directory.
        }
    }

    private static string CreateSourceCbz(string directory)
    {
        string path = Path.Combine(directory, "source.cbz");
        using ZipArchive zip = ZipFile.Open(path, ZipArchiveMode.Create);
        WriteEntry(zip, "001.jpg", new byte[] { 1, 2, 3 });
        WriteEntry(zip, "002.jpg", new byte[] { 4, 5, 6 });
        WriteEntry(zip, "ComicInfo.xml", "<ComicInfo/>"u8.ToArray());
        return path;
    }

    private static void WriteEntry(ZipArchive zip, string name, byte[] data)
    {
        ZipArchiveEntry entry = zip.CreateEntry(name);
        using Stream stream = entry.Open();
        stream.Write(data);
    }

    private static byte[] ReadEntry(ZipArchive zip, string name)
    {
        using Stream stream = zip.GetEntry(name)!.Open();
        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);
        return buffer.ToArray();
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void TryCommitPage_RejectsAStaleIdentity()
    {
        PageStreamSession session = _spool.GetOrCreateSession(11, "old", "engine", 1);
        FileStream output = _spool.BeginPageWrite(session, 0, out string temp);
        output.Dispose();

        // A concurrent manifest changes the identity, replacing the session with a new attempt.
        _spool.GetOrCreateSession(11, "new", "engine", 1);

        Assert.Equal(
            CommitPageResult.IdentityMismatch,
            _spool.TryCommitPage(session, "old", "engine", 0, temp)
        );
        Assert.False(_spool.IsComplete(session));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void TryCommitPage_DropsAPageWhoseTempFileWasDiscardedByAReset()
    {
        PageStreamSession session = _spool.GetOrCreateSession(103, "identity-a", "engine", 1);
        FileStream output = _spool.BeginPageWrite(session, 0, out string temp);
        output.Dispose();

        // Switching identity abandons the attempt holding the temp file; switching back creates yet
        // another attempt. The stale session must drop the page explicitly rather than letting the
        // commit write into an abandoned attempt.
        _spool.GetOrCreateSession(103, "identity-b", "engine", 1);
        _spool.GetOrCreateSession(103, "identity-a", "engine", 1);

        Assert.Equal(
            CommitPageResult.IdentityMismatch,
            _spool.TryCommitPage(session, "identity-a", "engine", 0, temp)
        );
        Assert.False(_spool.IsComplete(session));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void TryCommitPage_RejectsWhenOverBudget()
    {
        // The store measures the temp file's real bytes, so the budget is small enough that two
        // real pages can exhaust it.
        PageStreamSpool spool = CreateSpool(maxSpoolBytesPerTask: "100B");
        PageStreamSession session = spool.GetOrCreateSession(13, "identity", "engine", 2);

        FileStream first = spool.BeginPageWrite(session, 0, out string firstTemp);
        using (first)
        {
            first.Write(new byte[60]);
        }

        Assert.Equal(
            CommitPageResult.Committed,
            spool.TryCommitPage(session, "identity", "engine", 0, firstTemp)
        );

        FileStream second = spool.BeginPageWrite(session, 1, out string secondTemp);
        using (second)
        {
            second.Write(new byte[50]);
        }

        Assert.Equal(
            CommitPageResult.OverBudget,
            spool.TryCommitPage(session, "identity", "engine", 1, secondTemp)
        );
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void TryBeginAssembly_RejectsAfterRemoval()
    {
        PageStreamSession session = _spool.GetOrCreateSession(14, "identity", "engine", 1);
        Assert.True(_spool.TryBeginAssembly(session));

        _spool.Remove(14);
        _spool.EndAssembly(session);

        // Removal is terminal: a late upload must not re-run assembly on the deleted spool.
        Assert.False(_spool.TryBeginAssembly(session));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void TryBeginAssembly_RejectsAStaleIdentity()
    {
        PageStreamSession session = _spool.GetOrCreateSession(12, "old", "engine", 1);

        PageStreamSession current = _spool.GetOrCreateSession(12, "new", "engine", 1);

        Assert.NotSame(session, current);
        Assert.False(_spool.TryBeginAssembly(session, "old"));
        // The superseded session instance is finalized, so even the new identity cannot assemble it.
        Assert.False(_spool.TryBeginAssembly(session, "new"));
        Assert.True(_spool.TryBeginAssembly(current, "new"));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void TryBeginAssembly_IsExclusiveUntilEnded()
    {
        PageStreamSession session = _spool.GetOrCreateSession(9, "identity", "engine", 1);

        Assert.True(_spool.TryBeginAssembly(session));
        Assert.False(_spool.TryBeginAssembly(session));

        _spool.EndAssembly(session);

        Assert.True(_spool.TryBeginAssembly(session));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Assemble_PreservesNestedOutputPaths()
    {
        string directory = Directory.CreateTempSubdirectory("spool_nested").FullName;
        try
        {
            string path = Path.Combine(directory, "source.cbz");
            using (ZipArchive zip = ZipFile.Open(path, ZipArchiveMode.Create))
            {
                WriteEntry(zip, "ch1/001.jpg", new byte[] { 1, 2, 3 });
                WriteEntry(zip, "ComicInfo.xml", "<ComicInfo/>"u8.ToArray());
            }

            var pages = new List<SpoolPageDescriptor> { new(0, "ch1/001.jpg", "ch1/001.webp") };
            PageStreamSession session = _spool.GetOrCreateSession(
                4,
                "identity",
                "engine",
                pages.Count
            );
            string temp;
            using (FileStream page = _spool.BeginPageWrite(session, 0, out temp))
            {
                page.Write(new byte[] { 7, 8, 9 });
            }

            _spool.CommitPage(session, 0, temp);

            string destination = Path.Combine(directory, "out.cbz");
            _spool.Assemble(session, session.Identity, path, pages, destination);

            using ZipArchive output = ZipFile.OpenRead(destination);
            Assert.Equal(new byte[] { 7, 8, 9 }, ReadEntry(output, "ch1/001.webp"));
            Assert.NotNull(output.GetEntry("ComicInfo.xml"));
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Assemble_SkipsDuplicateSourceEntries()
    {
        string directory = Directory.CreateTempSubdirectory("spool_dup").FullName;
        try
        {
            string path = Path.Combine(directory, "source.cbz");
            using (ZipArchive zip = ZipFile.Open(path, ZipArchiveMode.Create))
            {
                WriteEntry(zip, "001.jpg", new byte[] { 1, 2, 3 });
                WriteEntry(zip, "001.jpg", new byte[] { 9, 9, 9 }); // duplicate entry name
                WriteEntry(zip, "ComicInfo.xml", "<ComicInfo/>"u8.ToArray());
            }

            // BuildPageDescriptors keeps only the first of a repeated entry name.
            var pages = new List<SpoolPageDescriptor> { new(0, "001.jpg", "001.webp") };
            PageStreamSession session = _spool.GetOrCreateSession(20, "identity", "engine", 1);
            string temp;
            using (FileStream page = _spool.BeginPageWrite(session, 0, out temp))
            {
                page.Write(new byte[] { 7, 8, 9 });
            }

            _spool.CommitPage(session, 0, temp);

            string destination = Path.Combine(directory, "out.cbz");
            // The duplicate source entry must be skipped, not treated as an output-name collision.
            _spool.Assemble(session, session.Identity, path, pages, destination);

            using ZipArchive output = ZipFile.OpenRead(destination);
            Assert.Equal(new byte[] { 7, 8, 9 }, ReadEntry(output, "001.webp"));
            Assert.NotNull(output.GetEntry("ComicInfo.xml"));
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task Assemble_WritesPagesInPageOrderNotSourceArchiveOrder()
    {
        // A reader uses the archive's physical order, and the manifest (and the whole-CBZ writer)
        // natural-sort the pages. A source whose zip order is 2 before 1 must therefore still come out
        // as 1 then 2, or the streamed CBZ and the whole-CBZ output disagree on page order — which the
        // code itself calls content-critical.
        string directory = Directory.CreateTempSubdirectory("spool_order").FullName;
        try
        {
            string path = Path.Combine(directory, "source.cbz");
            using (ZipArchive zip = ZipFile.Open(path, ZipArchiveMode.Create))
            {
                WriteEntry(zip, "002.jpg", new byte[] { 2 });
                WriteEntry(zip, "001.jpg", new byte[] { 1 });
            }

            var pages = new List<SpoolPageDescriptor>
            {
                new(0, "001.jpg", "001.webp"),
                new(1, "002.jpg", "002.webp"),
            };
            PageStreamSession session = await _spool.GetOrCreateSessionAsync(
                21,
                "identity",
                "engine",
                pages,
                path,
                destinationIdentity: null,
                TestContext.Current.CancellationToken
            );
            for (int index = 0; index < pages.Count; index++)
            {
                FileStream page = _spool.BeginPageWrite(session, index, out string temp);
                using (page)
                {
                    page.Write([(byte)(index + 10)]);
                }

                _spool.CommitPage(session, index, temp);
            }

            string destination = Path.Combine(directory, "out.cbz");
            _spool.Assemble(session, session.Identity, path, pages, destination);

            using ZipArchive output = ZipFile.OpenRead(destination);
            Assert.Equal(
                new[] { "001.webp", "002.webp" },
                output.Entries.Select(e => e.FullName).ToArray()
            );
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task WritePage_Assemble_ReplacesImagesAndCopiesOtherEntries()
    {
        string directory = Directory.CreateTempSubdirectory("spool_test").FullName;
        try
        {
            string source = CreateSourceCbz(directory);
            var pages = new List<SpoolPageDescriptor>
            {
                new(0, "001.jpg", "001.webp"),
                new(1, "002.jpg", "002.webp"),
            };
            PageStreamSession session = _spool.GetOrCreateSession(
                1,
                "identity",
                "engine",
                pages.Count
            );

            await _spool.WritePageAsync(
                session,
                0,
                new MemoryStream(new byte[] { 10, 11 }),
                TestContext.Current.CancellationToken
            );
            Assert.False(_spool.IsComplete(session));

            await _spool.WritePageAsync(
                session,
                1,
                new MemoryStream(new byte[] { 12, 13 }),
                TestContext.Current.CancellationToken
            );
            Assert.True(_spool.IsComplete(session));
            Assert.Equal(new[] { 0, 1 }, _spool.GetCompletedPages(session).OrderBy(i => i));

            string destination = Path.Combine(directory, "out.cbz");
            _spool.Assemble(session, session.Identity, source, pages, destination);

            using ZipArchive zip = ZipFile.OpenRead(destination);
            // Non-page entries first, then the pages in order: the order the whole-CBZ writer produces.
            Assert.Equal(
                new[] { "ComicInfo.xml", "001.webp", "002.webp" },
                zip.Entries.Select(e => e.FullName)
            );
            Assert.Equal(new byte[] { 10, 11 }, ReadEntry(zip, "001.webp"));
            Assert.Equal(new byte[] { 12, 13 }, ReadEntry(zip, "002.webp"));
            Assert.Equal("<ComicInfo/>"u8.ToArray(), ReadEntry(zip, "ComicInfo.xml"));
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task GetOrCreateSession_ReplacesTheSessionWhenIdentityChanges()
    {
        PageStreamSession session = _spool.GetOrCreateSession(2, "identity-a", "engine", 2);
        await _spool.WritePageAsync(
            session,
            0,
            new MemoryStream(new byte[] { 1 }),
            TestContext.Current.CancellationToken
        );
        Assert.Single(_spool.GetCompletedPages(session));

        PageStreamSession replaced = _spool.GetOrCreateSession(2, "identity-b", "engine", 2);

        // The identity changed, so the old attempt is abandoned and a fresh session wraps a new one:
        // the completed page must not leak into the new identity's chapter.
        Assert.NotSame(session, replaced);
        Assert.True(_spool.IsFinalized(session));
        Assert.Equal("identity-b", replaced.Identity);
        Assert.Empty(_spool.GetCompletedPages(replaced));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task GetOrCreateSession_ReplacesTheSessionWhenTheEngineChanges()
    {
        PageStreamSession session = _spool.GetOrCreateSession(30, "identity", "engine-a", 2);
        await _spool.WritePageAsync(
            session,
            0,
            new MemoryStream(new byte[] { 1 }),
            TestContext.Current.CancellationToken
        );
        Assert.Single(_spool.GetCompletedPages(session));

        PageStreamSession replaced = _spool.GetOrCreateSession(30, "identity", "engine-b", 2);

        // A different engine must discard the spool so pages from two engines are never mixed.
        Assert.NotSame(session, replaced);
        Assert.True(_spool.IsFinalized(session));
        Assert.Equal("engine-b", replaced.EngineIdentity);
        Assert.Empty(_spool.GetCompletedPages(replaced));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task WritePage_IsIdempotent()
    {
        PageStreamSession session = _spool.GetOrCreateSession(3, "identity", "engine", 1);

        await _spool.WritePageAsync(
            session,
            0,
            new MemoryStream(new byte[] { 1, 2, 3 }),
            TestContext.Current.CancellationToken
        );
        await _spool.WritePageAsync(
            session,
            0,
            new MemoryStream(new byte[] { 9 }),
            TestContext.Current.CancellationToken
        );

        Assert.True(_spool.IsComplete(session));
        Assert.Single(_spool.GetCompletedPages(session));
        using Stream page = File.OpenRead(session.PagePath(0));
        Assert.Equal(new byte[] { 9 }, ReadAll(page));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void TryCommitPage_IsIdempotentForAByteIdenticalReupload()
    {
        PageStreamSession session = _spool.GetOrCreateSession(111, "identity", "engine", 1);
        byte[] payload = { 1, 2, 3 };
        for (int upload = 0; upload < 2; upload++)
        {
            FileStream page = _spool.BeginPageWrite(session, 0, out string temp);
            using (page)
            {
                page.Write(payload);
            }

            // A byte-identical re-upload is reported as Committed (the store calls it Duplicate and
            // leaves the temp for us to delete), so the worker's retry is a no-op, not an error.
            Assert.Equal(
                CommitPageResult.Committed,
                _spool.TryCommitPage(session, "identity", "engine", 0, temp)
            );
        }

        Assert.Equal(3, _spool.GetTotalBytes(session));
        // The duplicate temp was removed and the bytes were not counted twice.
        Assert.Equal(
            new[] { "page_00000000.bin" },
            Directory.GetFiles(session.Attempt.PagesDirectory).Select(Path.GetFileName).ToArray()
        );
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task GetOrCreateSessionAsync_AdoptsAnInterruptedAttemptAfterRestart()
    {
        string directory = Directory.CreateTempSubdirectory("spool_adopt").FullName;
        PageStreamSpool? restarted = null;
        try
        {
            string source = CreateSourceCbz(directory);
            var pages = new List<SpoolPageDescriptor>
            {
                new(0, "001.jpg", "001.webp"),
                new(1, "002.jpg", "002.webp"),
            };
            PageStreamSession before = await _spool.GetOrCreateSessionAsync(
                110,
                "identity",
                "engine",
                pages,
                source,
                destinationIdentity: null,
                TestContext.Current.CancellationToken
            );
            await _spool.WritePageAsync(
                before,
                0,
                new MemoryStream(new byte[] { 7, 8, 9 }),
                TestContext.Current.CancellationToken
            );
            Assert.Single(_spool.GetCompletedPages(before));

            // Graceful shutdown releases the attempt lock and marks it Interrupted, as a server
            // restart does; a fresh process over the same spool directory must adopt the attempt.
            _spool.ShutdownGracefully();
            restarted = new PageStreamSpool(
                Substitute.For<ILogger<PageStreamSpool>>(),
                Options.Create(new UpscalerConfig { SpoolDirectory = _spoolDirectory })
            );
            PageStreamSession adopted = await restarted.GetOrCreateSessionAsync(
                110,
                "identity",
                "engine",
                pages,
                source,
                destinationIdentity: null,
                TestContext.Current.CancellationToken
            );

            Assert.Equal(before.AttemptId, adopted.AttemptId);
            Assert.Equal(before.Directory, adopted.Directory);
            Assert.Equal(new[] { 0 }, restarted.GetCompletedPages(adopted).ToArray());
            Assert.Equal(new byte[] { 7, 8, 9 }, File.ReadAllBytes(adopted.PagePath(0)));

            // The remaining page completes the adopted attempt.
            await restarted.WritePageAsync(
                adopted,
                1,
                new MemoryStream(new byte[] { 4, 5 }),
                TestContext.Current.CancellationToken
            );
            Assert.True(restarted.IsComplete(adopted));
        }
        finally
        {
            restarted?.ShutdownGracefully();
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task WritePageAsync_RemovesItsTempFileWhenTheCopyIsCancelled()
    {
        PageStreamSession session = _spool.GetOrCreateSession(310, "identity", "engine", 1);
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        // The copy throws TaskCanceledException, so match the cancellation base type.
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            _spool.WritePageAsync(
                session,
                0,
                new MemoryStream(new byte[] { 1, 2, 3 }),
                cancelled.Token
            )
        );

        // The page was never committed, so nothing may be left behind in the pages directory.
        Assert.Empty(Directory.GetFiles(session.Attempt.PagesDirectory));
        Assert.Empty(_spool.GetCompletedPages(session));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Remove_DeletesSpoolDirectory()
    {
        PageStreamSession session = _spool.GetOrCreateSession(4, "identity", "engine", 1);
        Directory.CreateDirectory(session.Directory);
        File.WriteAllBytes(session.PagePath(0), new byte[] { 1 });

        _spool.Remove(4);

        Assert.False(Directory.Exists(session.Directory));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void ReleaseInFlight_IsIsolatedFromAReplacedSession()
    {
        PageStreamSession session = _spool.GetOrCreateSession(40, "identity-a", "engine", 1);
        Assert.Equal(
            ReserveInFlightResult.Reserved,
            _spool.TryReserveInFlight(session, 0, 100, out long reservation)
        );

        // The identity changes and replaces the session: the new instance starts with its own
        // in-flight accounting.
        PageStreamSession replaced = _spool.GetOrCreateSession(40, "identity-b", "engine", 1);
        Assert.Equal(
            ReserveInFlightResult.Reserved,
            _spool.TryReserveInFlight(replaced, 0, 50, out _)
        );

        // Releasing the superseded session's reservation must not subtract from the new identity's
        // accounting.
        _spool.ReleaseInFlight(session, reservation, 100);
        Assert.Equal(50, replaced.InFlightByGeneration.Values.Single());
        Assert.Empty(session.InFlightByGeneration);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void AssemblePagesOnly_WritesTheMissingPagesToTheProvidedTempPath()
    {
        string directory = Directory.CreateTempSubdirectory("spool_repair").FullName;
        try
        {
            var pages = new List<SpoolPageDescriptor> { new(0, "001.jpg", "001.webp") };
            PageStreamSession session = _spool.GetOrCreateSession(41, "identity", "engine", 1);
            string temp;
            using (FileStream page = _spool.BeginPageWrite(session, 0, out temp))
            {
                page.Write(new byte[] { 7, 8, 9 });
            }

            _spool.CommitPage(session, 0, temp);

            // The repair finalize passes a fresh unique temp and commits it atomically, so the spool
            // writes to the given path and no longer deletes an existing destination itself.
            string destination = Path.Combine(directory, "missing.cbz");
            _spool.AssemblePagesOnly(session, session.Identity, pages, destination);

            using ZipArchive output = ZipFile.OpenRead(destination);
            Assert.Equal(new byte[] { 7, 8, 9 }, ReadEntry(output, "001.webp"));
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Assemble_ThrowsARestartExceptionWhenTheSourceArchiveChanged()
    {
        string directory = Directory.CreateTempSubdirectory("spool_changed").FullName;
        try
        {
            string path = Path.Combine(directory, "source.cbz");
            using (ZipArchive zip = ZipFile.Open(path, ZipArchiveMode.Create))
            {
                WriteEntry(zip, "001.jpg", new byte[] { 1, 2, 3 });
                WriteEntry(zip, "002.jpg", new byte[] { 4, 5, 6 });
            }

            // Descriptors only cover 001.jpg, so the archive no longer matches.
            var pages = new List<SpoolPageDescriptor> { new(0, "001.jpg", "001.webp") };
            PageStreamSession session = _spool.GetOrCreateSession(51, "identity", "engine", 1);
            string temp;
            using (FileStream page = _spool.BeginPageWrite(session, 0, out temp))
            {
                page.Write(new byte[] { 7, 8, 9 });
            }

            _spool.CommitPage(session, 0, temp);

            // Recoverable: the caller restarts the chapter instead of failing it terminally.
            PageStreamRestartException ex = Assert.Throws<PageStreamRestartException>(() =>
                _spool.Assemble(
                    session,
                    session.Identity,
                    path,
                    pages,
                    Path.Combine(directory, "out.cbz")
                )
            );
            Assert.True(ex.ResetSpool);
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Assemble_RejectsANonImageEntryOverTheArchiveBudget()
    {
        string directory = Directory.CreateTempSubdirectory("spool_budget").FullName;
        try
        {
            string path = Path.Combine(directory, "source.cbz");
            using (ZipArchive zip = ZipFile.Open(path, ZipArchiveMode.Create))
            {
                WriteEntry(zip, "001.jpg", new byte[] { 1, 2, 3 });
                // A non-image entry that a crafted archive can inflate far past its compressed size.
                WriteEntry(zip, "ComicInfo.xml", new byte[4096]);
            }

            // MaxSpoolBytesPerTask also caps the bytes copied out of pass-through entries while the
            // archive is assembled, so a small configured budget makes the cap testable.
            PageStreamSpool spool = CreateSpool(maxSpoolBytesPerTask: "1 KiB");

            var pages = new List<SpoolPageDescriptor> { new(0, "001.jpg", "001.webp") };
            PageStreamSession session = spool.GetOrCreateSession(80, "identity", "engine", 1);
            string temp;
            using (FileStream page = spool.BeginPageWrite(session, 0, out temp))
            {
                page.Write(new byte[] { 7, 8, 9 });
            }

            spool.CommitPage(session, 0, temp);

            Assert.Throws<InvalidDataException>(() =>
                spool.Assemble(
                    session,
                    session.Identity,
                    path,
                    pages,
                    Path.Combine(directory, "out.cbz")
                )
            );
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Assemble_CountsSpooledPageBytesAgainstTheSameArchiveBudget()
    {
        string directory = Directory.CreateTempSubdirectory("spool_budget_combined").FullName;
        try
        {
            string path = Path.Combine(directory, "source.cbz");
            using (ZipArchive zip = ZipFile.Open(path, ZipArchiveMode.Create))
            {
                WriteEntry(zip, "001.jpg", new byte[] { 1, 2, 3 });
                WriteEntry(zip, "ComicInfo.xml", new byte[400]);
            }

            PageStreamSpool spool = CreateSpool(maxSpoolBytesPerTask: "1 KiB");

            var pages = new List<SpoolPageDescriptor> { new(0, "001.jpg", "001.webp") };
            PageStreamSession session = spool.GetOrCreateSession(82, "identity", "engine", 1);
            string temp;
            using (FileStream page = spool.BeginPageWrite(session, 0, out temp))
            {
                page.Write(new byte[800]);
            }

            spool.CommitPage(session, 0, temp);

            // The 800-byte spooled page already consumes most of the 1 KiB budget. The 400-byte
            // pass-through entry fits on its own, but the assembled archive as a whole does not:
            // counting only the pass-through bytes would let this produce an archive well over the
            // operator's ceiling.
            Assert.Throws<InvalidDataException>(() =>
                spool.Assemble(
                    session,
                    session.Identity,
                    path,
                    pages,
                    Path.Combine(directory, "out.cbz")
                )
            );
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void BeginPageWrite_RestrictsTheSpoolDirectoryToTheCurrentUser()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        PageStreamSession session = _spool.GetOrCreateSession(81, "identity", "engine", 1);
        using (FileStream page = _spool.BeginPageWrite(session, 0, out _))
        {
            page.Write(new byte[] { 1 });
        }

        Assert.Equal(
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute,
            File.GetUnixFileMode(session.Directory)
        );
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void ForgetMissingPages_DropsPagesWhoseFileIsGone()
    {
        PageStreamSession session = _spool.GetOrCreateSession(52, "identity", "engine", 2);
        string temp;
        using (FileStream page = _spool.BeginPageWrite(session, 0, out temp))
        {
            page.Write(new byte[] { 1 });
        }

        _spool.CommitPage(session, 0, temp);
        Assert.Single(_spool.GetCompletedPages(session));

        File.Delete(session.PagePath(0));
        _spool.ForgetMissingPages(session);

        Assert.Empty(_spool.GetCompletedPages(session));
        Assert.Equal(0, _spool.GetTotalBytes(session));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void SweepStale_InterruptsAnIdleSessionAndKeepsAFreshOne()
    {
        PageStreamSession stale = _spool.GetOrCreateSession(60, "identity", "engine", 1);
        string temp;
        using (FileStream page = _spool.BeginPageWrite(stale, 0, out temp))
        {
            page.Write(new byte[] { 1 });
        }

        _spool.CommitPage(stale, 0, temp);
        // Age the session past the retention window.
        stale.LastTouchedUtc = DateTime.UtcNow - TimeSpan.FromHours(48);

        PageStreamSession fresh = _spool.GetOrCreateSession(61, "identity", "engine", 1);

        _spool.SweepStale(TimeSpan.FromHours(24));

        Assert.Null(_spool.TryGetSession(60));
        // Graceful interrupt, not deletion: the attempt stays on disk marked Interrupted for the
        // store's own TTL/LRU sweep, so a chapter resumed within the retention still finds its pages.
        Assert.True(stale.Finalized);
        Assert.True(Directory.Exists(stale.Directory));
        Assert.Equal(
            "Interrupted",
            File.ReadAllText(Path.Combine(stale.Directory, "STATE")).Trim()
        );
        // A live session must survive the sweep.
        Assert.Same(fresh, _spool.TryGetSession(61));
        Assert.True(Directory.Exists(fresh.Directory));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task PageSpoolSweepService_SweepsStaleSessionsOnStartup()
    {
        var cache = new PageContextCache();
        PageStreamSession session = _spool.GetOrCreateSession(70, "identity", "engine", 1);
        session.LastTouchedUtc = DateTime.UtcNow - TimeSpan.FromDays(2);

        var service = new PageSpoolSweepService(
            _spool,
            cache,
            Substitute.For<ILogger<PageSpoolSweepService>>()
        );

        // The startup sweep runs on the first continuation after startup rather than inline in StartAsync
        // (which would delay the host coming up), so a stale session left by a previous process is still
        // removed promptly instead of an hour later.
        await service.StartAsync(CancellationToken.None);
        try
        {
            // The startup sweep may run on the background task rather than inline; wait briefly for
            // it so the test is not order-dependent.
            DateTime deadline = DateTime.UtcNow.AddSeconds(5);
            while (_spool.TryGetSession(70) is not null && DateTime.UtcNow < deadline)
            {
                await Task.Delay(20, TestContext.Current.CancellationToken);
            }

            Assert.Null(_spool.TryGetSession(70));
            // Interrupted for adoption, not deleted: a restart resumes the chapter within retention.
            Assert.True(session.Finalized);
            Assert.True(Directory.Exists(session.Directory));
            Assert.Equal(
                "Interrupted",
                File.ReadAllText(Path.Combine(session.Directory, "STATE")).Trim()
            );
        }
        finally
        {
            await service.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void TryReserveInFlight_RejectsConcurrentReservationsThatExceedTheBudget()
    {
        PageStreamSession session = _spool.GetOrCreateSession(62, "identity", "engine", 2);

        // Neither page is committed yet, so both reservations must count against the budget.
        Assert.Equal(
            ReserveInFlightResult.Reserved,
            _spool.TryReserveInFlight(session, 0, PageStreamSpool.MaxTaskBytes - 1, out _)
        );
        // Only the peer's in-flight reservation pushes the second over, so it is retryable.
        Assert.Equal(
            ReserveInFlightResult.TransientlyFull,
            _spool.TryReserveInFlight(session, 1, 2, out _)
        );

        // Releasing the first reservation frees the budget for the second.
        _spool.ReleaseInFlight(session, session.Generation, PageStreamSpool.MaxTaskBytes - 1);
        Assert.Equal(
            ReserveInFlightResult.Reserved,
            _spool.TryReserveInFlight(session, 1, 2, out _)
        );
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void TryReserveInFlight_DistinguishesADeterministicOverflowFromATransientFullBudget()
    {
        PageStreamSpool spool = CreateSpool(maxSpoolBytesPerTask: "100B");
        PageStreamSession session = spool.GetOrCreateSession(63, "identity", "engine", 2);

        // Larger than the whole budget: no peer releasing can make it fit.
        Assert.Equal(
            ReserveInFlightResult.OverBudget,
            spool.TryReserveInFlight(session, 0, 101, out _)
        );

        // Fits the committed total alone, but not alongside another in-flight reservation.
        Assert.Equal(
            ReserveInFlightResult.Reserved,
            spool.TryReserveInFlight(session, 0, 60, out _)
        );
        Assert.Equal(
            ReserveInFlightResult.TransientlyFull,
            spool.TryReserveInFlight(session, 1, 60, out _)
        );
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void GetOrCreateSession_ReplacesAFinalizedSession()
    {
        PageStreamSession first = _spool.GetOrCreateSession(80, "identity", "engine", 1);
        // A finalized session's directory is gone; a later manifest must get a usable session, not
        // one whose BeginPageWrite would recreate the deleted directory.
        _spool.Remove(80);
        Assert.True(first.Finalized);

        PageStreamSession second = _spool.GetOrCreateSession(80, "identity", "engine", 1);

        Assert.NotSame(first, second);
        Assert.False(second.Finalized);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Assemble_ThrowsARestartExceptionWhenTheIdentityChanged()
    {
        string directory = Directory.CreateTempSubdirectory("spool_identity").FullName;
        try
        {
            string path = CreateSourceCbz(directory);
            var pages = new List<SpoolPageDescriptor>
            {
                new(0, "001.jpg", "001.webp"),
                new(1, "002.jpg", "002.webp"),
            };
            PageStreamSession session = _spool.GetOrCreateSession(90, "identity", "engine", 2);
            string temp;
            using (FileStream page = _spool.BeginPageWrite(session, 0, out temp))
            {
                page.Write(new byte[] { 1 });
            }

            _spool.CommitPage(session, 0, temp);

            // TryBeginAssembly validated the identity earlier; a reset in between must be caught here
            // rather than mixing two identities' page bytes into one archive.
            PageStreamRestartException ex = Assert.Throws<PageStreamRestartException>(() =>
                _spool.Assemble(
                    session,
                    "a-different-identity",
                    path,
                    pages,
                    Path.Combine(directory, "out.cbz")
                )
            );
            Assert.True(ex.ResetSpool);
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void SweepStale_KeepsAnAssemblingSession()
    {
        PageStreamSession session = _spool.GetOrCreateSession(91, "identity", "engine", 1);
        session.LastTouchedUtc = DateTime.UtcNow - TimeSpan.FromHours(48);
        Assert.True(_spool.TryBeginAssembly(session, session.Identity));

        _spool.SweepStale(TimeSpan.FromHours(24));

        // An in-progress assembly must not be swept, even when it looks idle.
        Assert.Same(session, _spool.TryGetSession(91));
        Assert.False(session.Finalized);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void BeginPageWrite_RejectsAFinalizedSession()
    {
        PageStreamSession session = _spool.GetOrCreateSession(95, "identity", "engine", 1);
        _spool.Remove(95);
        Assert.True(session.Finalized);

        // Refuse rather than recreate the deleted directory (which would leak an orphan dir).
        PageStreamRestartException ex = Assert.Throws<PageStreamRestartException>(() =>
            _spool.BeginPageWrite(session, 0, out _)
        );
        Assert.True(ex.ResetSpool);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void GetOrCreateSession_DoesNotResetASessionThatIsAssembling()
    {
        PageStreamSession session = _spool.GetOrCreateSession(100, "identity-a", "engine-a", 1);
        Assert.True(_spool.TryBeginAssembly(session, "identity-a"));

        // A competing manifest with a different content/engine identity must not reset (and delete)
        // the spool while the finalizer is running; it gets the in-progress session back instead, and
        // its worker restarts rather than corrupting the finalize.
        PageStreamSession competing = _spool.GetOrCreateSession(100, "identity-b", "engine-b", 1);

        Assert.Same(session, competing);
        Assert.Equal("identity-a", session.Identity);
        Assert.Equal("engine-a", session.EngineIdentity);

        // Once assembly ends, the new identity may replace the session with a fresh attempt.
        _spool.EndAssembly(session);
        PageStreamSession reset = _spool.GetOrCreateSession(100, "identity-b", "engine-b", 1);

        Assert.NotSame(session, reset);
        Assert.True(_spool.IsFinalized(session));
        Assert.Equal("identity-b", reset.Identity);
        Assert.Equal("engine-b", reset.EngineIdentity);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void IsFinalized_IsTrueAfterRemove()
    {
        PageStreamSession session = _spool.GetOrCreateSession(101, "identity", "engine", 1);
        Assert.False(_spool.IsFinalized(session));

        _spool.Remove(101);

        Assert.True(_spool.IsFinalized(session));
    }

    [Theory]
    [Trait("Category", "Unit")]
    [InlineData("001.jpg", true)]
    [InlineData("ch/001.jpg", true)]
    [InlineData("ch\\001.jpg", true)]
    [InlineData("page1..jpg", true)]
    // A colon is legal on Linux and must not silently drop the page; only a drive prefix is unsafe.
    [InlineData("Chapter 1: Intro/001.jpg", true)]
    [InlineData("a:b.jpg", true)]
    // "." and empty components collapse harmlessly; only a parent traversal is unsafe.
    [InlineData("./001.jpg", true)]
    [InlineData("a//b.jpg", true)]
    [InlineData("a/./b.jpg", true)]
    [InlineData("../evil.jpg", false)]
    [InlineData("..\\evil.jpg", false)]
    [InlineData(".. /evil.jpg", false)]
    [InlineData(".../evil.jpg", false)]
    [InlineData("C:/evil.jpg", false)]
    [InlineData("C:\\evil.jpg", false)]
    [InlineData("/etc/passwd", false)]
    [InlineData("\\evil.jpg", false)]
    public void IsSafeEntryName_RejectsTraversalAndWindowsForms(string name, bool expected)
    {
        Assert.Equal(expected, ArchiveEntryNameGuard.IsSafeEntryName(name));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void SweepStale_KeepsAnotherInstancesActiveAttemptAndReclaimsAnIdleOne()
    {
        // An attempt locked by a live owner is protected by its lock, not by a filesystem heartbeat,
        // so one instance's sweep must never reclaim another instance's active chapter; an unlocked
        // attempt older than the retention window is reclaimed.
        var active = CreateSpool();
        var idle = CreateSpool();
        var sweeper = CreateSpool();
        PageStreamSession activeSession = WriteOnePage(active, 300);
        PageStreamSession idleSession = WriteOnePage(idle, 301);

        // Graceful shutdown marks the idle attempt Interrupted and releases its lock; age it past the
        // retention window.
        idle.ShutdownGracefully();
        AgeAttempt(idleSession);

        sweeper.SweepStale(TimeSpan.FromHours(24));

        Assert.True(
            Directory.Exists(activeSession.Directory),
            "An attempt locked by another live instance must survive a sweep."
        );
        Assert.False(
            Directory.Exists(idleSession.Directory),
            "An unlocked, interrupted attempt older than the retention window is reclaimed."
        );
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void SweepStale_ReclaimsACrashedAttemptUnderAConfiguredSpoolDirectory()
    {
        // A crash leaves the attempt lock released (the OS drops it) with STATE still Active. The
        // sweep must treat that as an interrupted leftover and reclaim it once it is older than the
        // retention window, under the configured spool directory rather than a hard-coded temp path.
        var crashed = CreateSpool();
        PageStreamSession session = WriteOnePage(crashed, 302);
        // Simulate the process dying: release the attempt lock without writing a terminal state.
        session.Attempt.Dispose();
        AgeAttempt(session);

        var sweeper = CreateSpool();
        sweeper.SweepStale(TimeSpan.FromHours(24));

        Assert.False(Directory.Exists(session.Directory));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void SweepStale_LeavesUnrelatedSiblingsUnderAConfiguredSpoolDirectory()
    {
        // SpoolDirectory is operator-settable and may be shared, so the sweep must only reclaim its
        // own attempt directories and never an unrelated sibling.
        string unrelated = Path.Combine(_spoolDirectory, "unrelated");
        Directory.CreateDirectory(unrelated);
        File.WriteAllText(Path.Combine(unrelated, "keep.txt"), "keep");
        Directory.SetLastWriteTimeUtc(unrelated, DateTime.UtcNow - TimeSpan.FromDays(2));

        var spool = CreateSpool();
        PageStreamSession session = WriteOnePage(spool, 303);
        spool.ShutdownGracefully();
        AgeAttempt(session);

        var sweeper = CreateSpool();
        sweeper.SweepStale(TimeSpan.FromHours(24));

        Assert.True(
            Directory.Exists(unrelated),
            "An unrelated sibling under a shared spool directory must not be deleted."
        );
        Assert.False(
            Directory.Exists(session.Directory),
            "The spool's own stale attempt is reclaimed."
        );
    }

    private static PageStreamSession WriteOnePage(PageStreamSpool spool, int taskId)
    {
        PageStreamSession session = spool.GetOrCreateSession(taskId, "identity", "engine", 1);
        string temp;
        using (FileStream page = spool.BeginPageWrite(session, 0, out temp))
        {
            page.WriteByte(1);
        }

        spool.CommitPage(session, 0, temp);
        return session;
    }

    /// <summary>
    /// Ages the files the store's sweep judges staleness by (STATE, journal, pages and the page
    /// files) past the retention window. The attempt directory's own mtime is deliberately not
    /// consulted by the sweep.
    /// </summary>
    private static void AgeAttempt(PageStreamSession session)
    {
        DateTime old = DateTime.UtcNow - TimeSpan.FromDays(2);
        File.SetLastWriteTimeUtc(session.Attempt.StatePath, old);
        if (File.Exists(session.Attempt.JournalPath))
        {
            File.SetLastWriteTimeUtc(session.Attempt.JournalPath, old);
        }

        foreach (string file in Directory.EnumerateFiles(session.Attempt.PagesDirectory))
        {
            File.SetLastWriteTimeUtc(file, old);
        }

        Directory.SetLastWriteTimeUtc(session.Attempt.PagesDirectory, old);
    }

    private static byte[] ReadAll(Stream stream)
    {
        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);
        return buffer.ToArray();
    }
}
