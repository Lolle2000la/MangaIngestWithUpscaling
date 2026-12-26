using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace MangaIngestWithUpscaling.Shared.Services.Upscaling.Spool;

/// <summary>
///     What <see cref="PageSpoolJournal.LoadAndValidateAsync"/> trusted: the valid authoritative
///     record per page index, the clean journal byte length after validation, and whether the
///     journal had to be rewritten to become clean.
/// </summary>
/// <param name="Pages">Valid committed pages by index; the last structurally valid record per index is authoritative.</param>
/// <param name="TrustedByteOffset">Byte length of the clean journal after validation.</param>
/// <param name="Truncated">True when malformed, superseded, partial or invalid records were removed and the journal was rewritten atomically.</param>
public sealed record PageSpoolJournalValidation(
    IReadOnlyDictionary<int, PageSpoolJournal> Pages,
    long TrustedByteOffset,
    bool Truncated
);

/// <summary>
///     One committed page as recorded in the attempt's journal: a JSON line appended under the
///     attempt commit gate every time a page is moved into place. The journal is the adoption-time
///     source of truth for which pages are durable.
///     <para>
///     Writing appends a single JSON line and flushes it to disk. On adoption every complete line is
///     first parsed structurally; the last structurally valid record for a page index supersedes
///     earlier records for that index, and only that authoritative record is validated against the
///     page file (existence, exact length and SHA-256). A superseded record therefore does not
///     invalidate a replaced page. A partial trailing line is ignored, and the first malformed
///     middle line ends trust so nothing after it is trusted. When any malformed/partial record, any
///     dropped authoritative page, or any superseded record required cleanup, the journal is
///     rewritten atomically with only the valid authoritative records so later appends start clean.
///     </para>
/// </summary>
public sealed record PageSpoolJournal(
    [property: JsonPropertyName("index")] int Index,
    [property: JsonPropertyName("file")] string File,
    [property: JsonPropertyName("length")] long Length,
    [property: JsonPropertyName("sha256")] string Sha256,
    [property: JsonPropertyName("committed_utc")] DateTime CommittedUtc,
    // Per-page execution metadata, omitted when absent so legacy lines stay byte-identical and an
    // older build reading a newer journal simply ignores the unknown property. It never takes part
    // in validation: a record is satisfied by the page file's length and SHA-256 alone.
    [property: JsonPropertyName("page_upscale_metadata")]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        PageUpscaleJsonDto? PageUpscaleMetadata = null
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
    /// <param name="metadata">
    ///     Per-page execution metadata to record with the page; null writes the legacy line shape
    ///     with no <c>page_upscale_metadata</c> property.
    /// </param>
    public static void Append(
        PageSpoolAttempt attempt,
        int pageIndex,
        long length,
        string sha256,
        PageUpscaleMetadata? metadata = null
    )
    {
        PageSpoolJournal entry = new(
            pageIndex,
            Path.GetFileName(attempt.PagePath(pageIndex)),
            length,
            sha256,
            DateTime.UtcNow,
            metadata is null ? null : PageUpscaleMetadataJsonMapping.ToJson(metadata)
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
    ///     Reads the journal of <paramref name="attemptDirectory"/>, validates it and rewrites it
    ///     atomically when needed. Complete lines are parsed structurally first: a record is
    ///     structurally valid only when it parses, names a manifest page with the expected file
    ///     name, carries a plausible length and SHA-256 format. The first structurally invalid line
    ///     ends trust — nothing from it on is trusted — while a partial trailing line without a
    ///     newline is simply ignored. The last structurally valid record per page index is
    ///     authoritative; earlier records for the same index are superseded and need no file check.
    ///     Each authoritative record is then satisfied only when its page file exists with exactly
    ///     the recorded length and SHA-256; an unsatisfied authoritative record drops that page only,
    ///     never the other pages' valid records. When the journal is not already canonical (a
    ///     malformed/partial line, a superseded record, or a dropped page), it is rewritten
    ///     atomically with only the valid authoritative records so subsequent appends start clean.
    ///     Also deletes orphan <c>*.tmp*</c> files under the attempt and pages directories — call
    ///     this under the attempt lock.
    /// </summary>
    public static async Task<PageSpoolJournalValidation> LoadAndValidateAsync(
        string attemptDirectory,
        PageSpoolManifest manifest,
        long maxTaskBytes
    )
    {
        string pagesDirectory = Path.Combine(attemptDirectory, "pages");
        PageSpoolFileIo.DeleteOrphanTempFiles(attemptDirectory);
        PageSpoolFileIo.DeleteOrphanTempFiles(pagesDirectory);

        string journalPath = Path.Combine(attemptDirectory, "journal.jsonl");
        if (!System.IO.File.Exists(journalPath))
        {
            return new PageSpoolJournalValidation(
                new Dictionary<int, PageSpoolJournal>(),
                0,
                false
            );
        }

        byte[] journal = await System.IO.File.ReadAllBytesAsync(journalPath);
        var structurallyValid = new List<PageSpoolJournal>();
        int position = 0;
        bool needsRewrite = false;
        while (position < journal.Length)
        {
            int newline = Array.IndexOf(journal, (byte)'\n', position);
            if (newline < 0)
            {
                // A trailing line without a newline is a torn write: ignore it and clean it off.
                needsRewrite = true;
                break;
            }

            int lineLength = newline - position;
            PageSpoolJournal? entry = TryParseLine(journal.AsSpan(position, lineLength));
            position = newline + 1;
            if (entry is null || !HasValidSchema(entry, manifest, maxTaskBytes))
            {
                // Stop trusting here: a malformed middle line invalidates itself and everything after
                // it, including lines that would otherwise look well-formed.
                needsRewrite = true;
                break;
            }

            structurallyValid.Add(entry);
        }

        // Take the last structurally valid record per page index as authoritative. Superseded
        // records (an earlier version of a page later replaced and re-journalled) are ignored for
        // validation; they only mean the journal is not canonical and should be cleaned.
        var authoritative = new Dictionary<int, PageSpoolJournal>();
        foreach (PageSpoolJournal entry in structurallyValid)
        {
            authoritative[entry.Index] = entry;
        }

        if (authoritative.Count != structurallyValid.Count)
        {
            needsRewrite = true;
        }

        var validPages = new Dictionary<int, PageSpoolJournal>();
        foreach (PageSpoolJournal entry in authoritative.Values)
        {
            if (IsSatisfied(entry, pagesDirectory))
            {
                validPages[entry.Index] = entry;
            }
            else
            {
                // The page file vanished or no longer matches the authoritative record: drop this
                // page only and leave every other validated page reusable.
                needsRewrite = true;
            }
        }

        long trustedLength;
        if (needsRewrite)
        {
            trustedLength = RewriteCleanJournal(
                journalPath,
                validPages.Values.OrderBy(entry => entry.Index)
            );
        }
        else
        {
            trustedLength = journal.LongLength;
        }

        return new PageSpoolJournalValidation(validPages, trustedLength, needsRewrite);
    }

    private static PageSpoolJournal? TryParseLine(ReadOnlySpan<byte> line)
    {
        if (line.Length == 0)
        {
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

    private static bool HasValidSchema(
        PageSpoolJournal entry,
        PageSpoolManifest manifest,
        long maxTaskBytes
    )
    {
        if (!manifest.Pages.Any(page => page.Index == entry.Index))
        {
            return false;
        }

        return string.Equals(entry.File, $"page_{entry.Index:D8}.bin", StringComparison.Ordinal)
            && entry.Length > 0
            && entry.Length <= maxTaskBytes
            && IsSha256Hex(entry.Sha256);
    }

    private static bool IsSatisfied(PageSpoolJournal entry, string pagesDirectory)
    {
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

    private static long RewriteCleanJournal(
        string journalPath,
        IEnumerable<PageSpoolJournal> entries
    )
    {
        string? directory = Path.GetDirectoryName(journalPath);
        if (string.IsNullOrEmpty(directory))
        {
            directory = ".";
        }

        string tempPath = Path.Combine(
            directory,
            $"{Path.GetFileName(journalPath)}.{Guid.NewGuid():N}.tmp"
        );
        try
        {
            long length = 0;
            using (
                FileStream stream = new(
                    tempPath,
                    FileMode.CreateNew,
                    FileAccess.Write,
                    FileShare.None,
                    4096,
                    FileOptions.Asynchronous
                )
            )
            {
                foreach (PageSpoolJournal entry in entries)
                {
                    byte[] line = JsonSerializer.SerializeToUtf8Bytes(
                        entry,
                        PageSpoolJsonContext.Default.PageSpoolJournal
                    );
                    stream.Write(line);
                    stream.WriteByte((byte)'\n');
                    length += line.Length + 1;
                }

                stream.Flush(flushToDisk: true);
            }

            System.IO.File.Move(tempPath, journalPath, overwrite: true);
            return length;
        }
        catch
        {
            PageSpoolFileIo.TryDelete(tempPath);
            throw;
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
