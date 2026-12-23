using System.IO.Compression;
using MangaIngestWithUpscaling.Shared.Services.Upscaling;
using MangaIngestWithUpscaling.Shared.Services.Upscaling.Spool;

namespace MangaIngestWithUpscaling.Shared.Tests.Services.Upscaling.Spool;

public class PageSpoolArchiveAssemblerTests
{
    [Fact]
    public void Assemble_NonImageEntriesFirstThenPagesInIndexOrder()
    {
        using var env = new SpoolTestEnvironment();
        string source = CreateSourceArchive(
            env,
            ("ComicInfo.xml", "<comic/>"),
            ("1.png", new byte[] { 1 }),
            ("2.png", new byte[] { 2 }),
            ("notes.txt", "notes")
        );

        string pagesDir = env.TrackTempDirectory("pages");
        WritePage(pagesDir, 0, [10]);
        WritePage(pagesDir, 1, [20]);

        string destination = Path.Combine(env.Root, "out.cbz");
        PageSpoolArchiveAssembler.Assemble(
            source,
            Descriptors(("1.png", "001.png"), ("2.png", "002.png")),
            index => Path.Combine(pagesDir, $"page_{index:D8}.bin"),
            destination,
            maxEntryBytes: 1024,
            maxArchiveBytes: 1024 * 1024
        );

        using ZipArchive output = ZipFile.OpenRead(destination);
        Assert.Equal(
            ["ComicInfo.xml", "notes.txt", "001.png", "002.png"],
            output.Entries.Select(entry => entry.FullName).ToArray()
        );
        Assert.Equal([20], ReadEntry(output, "002.png"));
    }

    [Fact]
    public void Assemble_DuplicateSourceEntry_FirstOccurrenceWins()
    {
        using var env = new SpoolTestEnvironment();
        string source = CreateSourceArchive(
            env,
            ("notes.txt", "first"),
            ("1.png", new byte[] { 1 }),
            ("notes.txt", "second")
        );

        string pagesDir = env.TrackTempDirectory("pages");
        WritePage(pagesDir, 0, [10]);

        string destination = Path.Combine(env.Root, "out.cbz");
        PageSpoolArchiveAssembler.Assemble(
            source,
            Descriptors(("1.png", "001.png")),
            index => Path.Combine(pagesDir, $"page_{index:D8}.bin"),
            destination,
            maxEntryBytes: 1024,
            maxArchiveBytes: 1024 * 1024
        );

        using ZipArchive output = ZipFile.OpenRead(destination);
        Assert.Equal(2, output.Entries.Count);
        Assert.Equal("first", ReadEntryString(output, "notes.txt"));
    }

    [Fact]
    public void Assemble_DuplicateOutputName_Throws()
    {
        using var env = new SpoolTestEnvironment();
        string source = CreateSourceArchive(
            env,
            ("1.png", new byte[] { 1 }),
            ("2.png", new byte[] { 2 })
        );

        string pagesDir = env.TrackTempDirectory("pages");
        WritePage(pagesDir, 0, [10]);
        WritePage(pagesDir, 1, [20]);

        string destination = Path.Combine(env.Root, "out.cbz");
        Assert.Throws<InvalidOperationException>(() =>
            PageSpoolArchiveAssembler.Assemble(
                source,
                Descriptors(("1.png", "same.png"), ("2.png", "same.png")),
                index => Path.Combine(pagesDir, $"page_{index:D8}.bin"),
                destination,
                maxEntryBytes: 1024,
                maxArchiveBytes: 1024 * 1024
            )
        );
    }

    [Fact]
    public void Assemble_SourceChanged_RestartsWithSpoolReset()
    {
        using var env = new SpoolTestEnvironment();
        // The descriptors were resolved against an archive that since gained a page.
        string source = CreateSourceArchive(
            env,
            ("1.png", new byte[] { 1 }),
            ("2.png", new byte[] { 2 })
        );

        string pagesDir = env.TrackTempDirectory("pages");
        WritePage(pagesDir, 0, [10]);

        string destination = Path.Combine(env.Root, "out.cbz");
        PageStreamRestartException ex = Assert.Throws<PageStreamRestartException>(() =>
            PageSpoolArchiveAssembler.Assemble(
                source,
                Descriptors(("1.png", "001.png")),
                index => Path.Combine(pagesDir, $"page_{index:D8}.bin"),
                destination,
                maxEntryBytes: 1024,
                maxArchiveBytes: 1024 * 1024
            )
        );

        Assert.True(ex.ResetSpool);
    }

    [Fact]
    public void Assemble_MissingPage_RestartsWithoutSpoolReset()
    {
        using var env = new SpoolTestEnvironment();
        // Both images are in the source, so the descriptor set matches; page 1's spooled file is
        // simply not there.
        string source = CreateSourceArchive(
            env,
            ("1.png", new byte[] { 1 }),
            ("2.png", new byte[] { 2 })
        );

        string pagesDir = env.TrackTempDirectory("pages");
        WritePage(pagesDir, 0, [10]);
        // Page 1's file was never written (or was reclaimed).

        string destination = Path.Combine(env.Root, "out.cbz");
        PageStreamRestartException ex = Assert.Throws<PageStreamRestartException>(() =>
            PageSpoolArchiveAssembler.Assemble(
                source,
                Descriptors(("1.png", "001.png"), ("2.png", "002.png")),
                index => Path.Combine(pagesDir, $"page_{index:D8}.bin"),
                destination,
                maxEntryBytes: 1024,
                maxArchiveBytes: 1024 * 1024
            )
        );

        Assert.False(ex.ResetSpool);
    }

    [Fact]
    public void Assemble_EntryOverLimit_Throws()
    {
        using var env = new SpoolTestEnvironment();
        string source = CreateSourceArchive(
            env,
            ("1.png", new byte[] { 1 }),
            ("notes.txt", "0123456789")
        );

        string pagesDir = env.TrackTempDirectory("pages");
        WritePage(pagesDir, 0, [10]);

        string destination = Path.Combine(env.Root, "out.cbz");
        Assert.Throws<InvalidDataException>(() =>
            PageSpoolArchiveAssembler.Assemble(
                source,
                Descriptors(("1.png", "001.png")),
                index => Path.Combine(pagesDir, $"page_{index:D8}.bin"),
                destination,
                maxEntryBytes: 5,
                maxArchiveBytes: 1024 * 1024
            )
        );
    }

    [Fact]
    public void Assemble_ArchiveOverLimit_CountsPrecomputedPageBytes()
    {
        using var env = new SpoolTestEnvironment();
        string source = CreateSourceArchive(
            env,
            ("1.png", new byte[] { 1 }),
            ("2.png", new byte[] { 2 }),
            ("notes.txt", "0123456789")
        );

        string pagesDir = env.TrackTempDirectory("pages");
        WritePage(pagesDir, 0, new byte[5]);
        WritePage(pagesDir, 1, new byte[5]);

        // Two 5-byte pages (10 total) plus the 10-byte pass-through entry fits exactly in 20.
        // Passing the committed page total (10) as precomputed must count it once, not add it
        // again while copying the pages (the double-count would total 30 and reject).
        string precomputedDestination = Path.Combine(env.Root, "precomputed.cbz");
        PageSpoolArchiveAssembler.Assemble(
            source,
            Descriptors(("1.png", "001.png"), ("2.png", "002.png")),
            index => Path.Combine(pagesDir, $"page_{index:D8}.bin"),
            precomputedDestination,
            maxEntryBytes: 1024,
            maxArchiveBytes: 20,
            precomputedPageBytes: 10
        );
        using (ZipArchive accepted = ZipFile.OpenRead(precomputedDestination))
        {
            Assert.Equal(3, accepted.Entries.Count);
        }

        // One byte below the single-counted total rejects with or without the precomputed total.
        string precomputedOver = Path.Combine(env.Root, "precomputed-over.cbz");
        Assert.Throws<InvalidDataException>(() =>
            PageSpoolArchiveAssembler.Assemble(
                source,
                Descriptors(("1.png", "001.png"), ("2.png", "002.png")),
                index => Path.Combine(pagesDir, $"page_{index:D8}.bin"),
                precomputedOver,
                maxEntryBytes: 1024,
                maxArchiveBytes: 19,
                precomputedPageBytes: 10
            )
        );

        string derivedDestination = Path.Combine(env.Root, "derived.cbz");
        PageSpoolArchiveAssembler.Assemble(
            source,
            Descriptors(("1.png", "001.png"), ("2.png", "002.png")),
            index => Path.Combine(pagesDir, $"page_{index:D8}.bin"),
            derivedDestination,
            maxEntryBytes: 1024,
            maxArchiveBytes: 20,
            precomputedPageBytes: 0
        );
        using (ZipArchive accepted = ZipFile.OpenRead(derivedDestination))
        {
            Assert.Equal(3, accepted.Entries.Count);
        }

        string derivedOver = Path.Combine(env.Root, "derived-over.cbz");
        Assert.Throws<InvalidDataException>(() =>
            PageSpoolArchiveAssembler.Assemble(
                source,
                Descriptors(("1.png", "001.png"), ("2.png", "002.png")),
                index => Path.Combine(pagesDir, $"page_{index:D8}.bin"),
                derivedOver,
                maxEntryBytes: 1024,
                maxArchiveBytes: 19,
                precomputedPageBytes: 0
            )
        );
    }

    private static string CreateSourceArchive(
        SpoolTestEnvironment env,
        params (string Name, object Content)[] entries
    )
    {
        string path = Path.Combine(env.Root, $"source-{Guid.NewGuid():N}.cbz");
        using ZipArchive archive = ZipFile.Open(path, ZipArchiveMode.Create);
        foreach ((string name, object content) in entries)
        {
            ZipArchiveEntry entry = archive.CreateEntry(name);
            using Stream stream = entry.Open();
            if (content is byte[] bytes)
            {
                stream.Write(bytes);
            }
            else
            {
                using StreamWriter writer = new(stream);
                writer.Write((string)content);
            }
        }

        return path;
    }

    private static IReadOnlyList<PageSpoolPageDescriptor> Descriptors(
        params (string Source, string Output)[] pages
    ) =>
        [
            .. pages.Select(
                (page, index) => new PageSpoolPageDescriptor(index, page.Source, page.Output)
            ),
        ];

    private static void WritePage(string pagesDir, int index, byte[] content) =>
        File.WriteAllBytes(Path.Combine(pagesDir, $"page_{index:D8}.bin"), content);

    private static byte[] ReadEntry(ZipArchive archive, string name)
    {
        using Stream entryStream = archive.GetEntry(name)!.Open();
        using MemoryStream memory = new();
        entryStream.CopyTo(memory);
        return memory.ToArray();
    }

    private static string ReadEntryString(ZipArchive archive, string name) =>
        System.Text.Encoding.UTF8.GetString(ReadEntry(archive, name));
}
