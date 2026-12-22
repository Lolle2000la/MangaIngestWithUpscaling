using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace MangaIngestWithUpscaling.Shared.Services.Upscaling.Spool;

/// <summary>
///     What <see cref="PageSpoolJournal.LoadAndValidateAsync"/> trusted: the last valid record per
///     page index, the journal byte offset up to which every record was validated, and whether the
///     journal was truncated back to that offset.
/// </summary>
/// <param name="Pages">Valid committed pages by index; the last valid record per index wins.</param>
/// <param name="TrustedByteOffset">Journal bytes up to and including the last trusted record.</param>
/// <param name="Truncated">True when untrusted trailing bytes were removed from the journal.</param>
public sealed record PageSpoolJournalValidation(
    IReadOnlyDictionary<int, PageSpoolJournal> Pages,
    long TrustedByteOffset,
    bool Truncated
);

/// <summary>
///     One committed page as recorded in the attempt's journal: a JSON line appended under the
///     attempt commit gate every time a page is moved into place. The journal is the adoption-time
///     source of truth for which pages are durable, so every record is validated against the manifest
///     and the page file it names before it is trusted.
///     <para>
///     Writing appends a single JSON line and flushes it to disk; reading on adoption validates
///     every complete record against the manifest and the page files, stops trusting at the first
///     record that is malformed or unsatisfied, and truncates the journal back to the last trusted
///     byte so the next append starts clean.
///     </para>
/// </summary>
public sealed record PageSpoolJournal(
    [property: JsonPropertyName("index")] int Index,
    [property: JsonPropertyName("file")] string File,
    [property: JsonPropertyName("length")] long Length,
    [property: JsonPropertyName("sha256")] string Sha256,
    [property: JsonPropertyName("committed_utc")] DateTime CommittedUtc
)
{
    /// <summary>Streams one file's SHA-256 as lowercase hex.</summary>
    public static string ComputeSha256(string path)
    {
        using FileStream stream = System.IO.File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }

    /// <summary>
    ///     Appends one journal record and flushes it to disk. The caller must hold the attempt commit
    ///     gate: interleaved appends would corrupt the line-based format.
    /// </summary>
    public static void Append(PageSpoolAttempt attempt, int pageIndex, long length, string sha256)
    {
        PageSpoolJournal entry = new(
            pageIndex,
            Path.GetFileName(attempt.PagePath(pageIndex)),
            length,
            sha256,
            DateTime.UtcNow
        );
        byte[] line = JsonSerializer.SerializeToUtf8Bytes(
            entry,
            PageSpoolJsonContext.Default.PageSpoolJournal
        );
        line = [.. line, (byte)'\n'];

        using FileStream stream = new(
            attempt.JournalPath,
            FileMode.Append,
            FileAccess.Write,
            FileShare.None,
            4096,
            FileOptions.Asynchronous
        );
        stream.Write(line);
        stream.Flush(flushToDisk: true);
    }

    /// <summary>
    ///     Reads the journal of <paramref name="attemptDirectory"/>, validates every record, and
    ///     truncates untrusted trailing bytes. A record is trusted only when it parses, names a
    ///     manifest page with the expected file name, carries a plausible length and hash format,
    ///     and the page file exists with exactly that length and SHA-256. The first record that is
    ///     malformed or unsatisfied ends trust: everything from it on is dropped and the journal is
    ///     cut back to the last trusted byte offset. A partial trailing line (no newline, or a
    ///     torn write) is ignored and truncated like any other untrusted tail. Also deletes orphan
    ///     <c>*.tmp*</c> files under the pages directory — call this under the attempt lock.
    /// </summary>
    public static async Task<PageSpoolJournalValidation> LoadAndValidateAsync(
        string attemptDirectory,
        PageSpoolManifest manifest,
        long maxTaskBytes
    )
    {
        string pagesDirectory = Path.Combine(attemptDirectory, "pages");
        PageSpoolFileIo.DeleteOrphanTempFiles(pagesDirectory);

        var pages = new Dictionary<int, PageSpoolJournal>();
        string journalPath = Path.Combine(attemptDirectory, "journal.jsonl");
        if (!System.IO.File.Exists(journalPath))
        {
            return new PageSpoolJournalValidation(pages, 0, false);
        }

        byte[] journal = await System.IO.File.ReadAllBytesAsync(journalPath);
        long trustedOffset = 0;
        int position = 0;
        while (position < journal.Length)
        {
            int newline = Array.IndexOf(journal, (byte)'\n', position);
            if (newline < 0)
            {
                // A trailing line without a newline is a torn write: ignore it and cut it off.
                break;
            }

            int lineLength = newline - position;
            long lineStart = position;
            position = newline + 1;

            PageSpoolJournal? entry = TryParseLine(
                journal.AsSpan(position - lineLength - 1, lineLength)
            );
            if (entry is null || !IsValid(entry, manifest, pagesDirectory, maxTaskBytes))
            {
                // Stop trusting here; everything from this line on is unverified.
                break;
            }

            pages[entry.Index] = entry;
            trustedOffset = position;
        }

        bool truncated = trustedOffset < journal.Length;
        if (truncated)
        {
            using FileStream stream = new(
                journalPath,
                FileMode.Open,
                FileAccess.Write,
                FileShare.None
            );
            stream.SetLength(trustedOffset);
            stream.Flush(flushToDisk: true);
        }

        return new PageSpoolJournalValidation(pages, trustedOffset, truncated);
    }

    private static PageSpoolJournal? TryParseLine(ReadOnlySpan<byte> line)
    {
        if (line.Length == 0)
        {
            // An empty line carries no record; treat it as the end of trusted content rather than
            // failing the whole journal.
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize(line, PageSpoolJsonContext.Default.PageSpoolJournal);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static bool IsValid(
        PageSpoolJournal entry,
        PageSpoolManifest manifest,
        string pagesDirectory,
        long maxTaskBytes
    )
    {
        if (!manifest.Pages.Any(page => page.Index == entry.Index))
        {
            return false;
        }

        if (
            !string.Equals(entry.File, $"page_{entry.Index:D8}.bin", StringComparison.Ordinal)
            || entry.Length <= 0
            || entry.Length > maxTaskBytes
            || !IsSha256Hex(entry.Sha256)
        )
        {
            return false;
        }

        string pagePath = Path.Combine(pagesDirectory, entry.File);
        if (!System.IO.File.Exists(pagePath))
        {
            return false;
        }

        try
        {
            if (new FileInfo(pagePath).Length != entry.Length)
            {
                return false;
            }

            return string.Equals(ComputeSha256(pagePath), entry.Sha256, StringComparison.Ordinal);
        }
        catch (IOException)
        {
            return false;
        }
    }

    private static bool IsSha256Hex(string? value)
    {
        if (value is null || value.Length != 64)
        {
            return false;
        }

        foreach (char c in value)
        {
            bool hex = (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F');
            if (!hex)
            {
                return false;
            }
        }

        return true;
    }
}
