using System.Security.Cryptography;
using System.Text;
using MangaIngestWithUpscaling.Services.MetadataHandling;
using Microsoft.Extensions.Logging.Abstractions;

namespace MangaIngestWithUpscaling.Tests.Services.MetadataHandling;

/// <summary>
/// The durable journal is the only authority an interrupted whole-manga rename can be recovered
/// from, so its file-name rules, atomic write/read behaviour and the malformed/foreign refusal
/// paths are pinned here. A regression in any of them turns crash recovery into silent data loss.
/// </summary>
public class MangaRenameJournalTests
{
    private static MangaRenameJournalRecord SampleRecord(string operationId = "op-1") =>
        new()
        {
            OperationId = operationId,
            MangaId = 7,
            LibraryId = 3,
            NotUpscaledRoot = "/tmp/library",
            UpscaledRoot = "/tmp/library-upscaled",
            OldTitle = "Old Series",
            TargetTitle = "New Series",
            AddOldTitleToOtherTitles = true,
            OldOtherTitles = ["Alt"],
            Phase = MangaRenameJournalPhase.Committing,
            RollbackRequested = false,
            Chapters =
            [
                new MangaRenameJournalChapterEntry
                {
                    ChapterId = 11,
                    FileName = "Chapter 1.cbz",
                    OldRelativePath = "Old Series/Chapter 1.cbz",
                    NewRelativePath = "New Series/Chapter 1.cbz",
                    OldOriginalFullPath = "/tmp/library/Old Series/Chapter 1.cbz",
                    NewOriginalFullPath = "/tmp/library/New Series/Chapter 1.cbz",
                    OldUpscaledFullPath = null,
                    NewUpscaledFullPath = null,
                    OriginalBackupPath = "/tmp/library/.miwu-rename-backup-op-1-11-orig.cbz",
                    Actions =
                    [
                        MangaRenameJournalAction.BackupCreated,
                        MangaRenameJournalAction.MetadataRewritten,
                        MangaRenameJournalAction.OriginalMoved,
                    ],
                    CreatedDirectories = ["/tmp/library/New Series"],
                },
            ],
        };

    [Fact]
    public void JournalFileNameAndPathFollowTheDurableNamingRules()
    {
        Assert.Equal(
            ".miwu-manga-rename-journal-op-42.json",
            MangaRenameJournal.JournalFileName("op-42")
        );
        Assert.Equal(
            Path.Combine("/tmp/library", ".miwu-manga-rename-journal-op-42.json"),
            MangaRenameJournal.JournalPath("/tmp/library", "op-42")
        );
        Assert.Equal(
            ".miwu-rename-backup-op-42-11-up",
            MangaRenameJournal.BackupFileName("op-42", 11, upscaled: true)
        );
        Assert.Equal(
            ".miwu-rename-backup-op-42-11-orig",
            MangaRenameJournal.BackupFileName("op-42", 11, upscaled: false)
        );

        Assert.Throws<ArgumentException>(() => MangaRenameJournal.JournalFileName(" "));
        Assert.Throws<ArgumentException>(() => MangaRenameJournal.JournalPath("", "op-42"));
    }

    [Theory]
    [InlineData("op-1", true)]
    [InlineData("op_2", true)]
    [InlineData("ABC123", true)]
    [InlineData("", false)]
    [InlineData("   ", false)]
    [InlineData("op/42", false)]
    [InlineData("op 42", false)]
    [InlineData("op.42", false)]
    [InlineData("op\\42", false)]
    public void IsValidOperationIdAcceptsOnlyFileSafeIdentifiers(string operationId, bool expected)
    {
        Assert.Equal(expected, MangaRenameJournal.IsValidOperationId(operationId));
    }

    [Fact]
    public void IsValidOperationIdRejectsIdentifiersLongerThanTheFileNameBudget()
    {
        Assert.False(MangaRenameJournal.IsValidOperationId(new string('a', 129)));
        Assert.True(MangaRenameJournal.IsValidOperationId(new string('a', 128)));
    }

    [Fact]
    public void NamePredicatesSeparateJournalsFromBackups()
    {
        Assert.True(MangaRenameJournal.IsRenameJournalName(".miwu-manga-rename-journal-op-1.json"));
        Assert.False(MangaRenameJournal.IsRenameJournalName(".miwu-manga-rename-journal-op-1"));
        Assert.False(MangaRenameJournal.IsRenameJournalName(".miwu-rename-backup-op-1-11-orig"));
        Assert.True(MangaRenameJournal.IsRenameBackupName(".miwu-rename-backup-op-1-11-orig.cbz"));
        Assert.False(MangaRenameJournal.IsRenameBackupName(".miwu-manga-rename-journal-op-1.json"));
    }

    [Fact]
    public async Task WriteThenReadRoundTripsTheRecordAndLeavesNoTempSibling()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string root = Directory.CreateTempSubdirectory("rename-journal-").FullName;
        try
        {
            MangaRenameJournalRecord record = SampleRecord();
            string journalPath = MangaRenameJournal.JournalPath(root, record.OperationId);
            await MangaRenameJournal.WriteAsync(journalPath, record, ct);

            MangaRenameJournalReadResult read = await MangaRenameJournal.ReadAsync(journalPath, ct);
            Assert.Equal(MangaRenameJournalReadStatus.Valid, read.Status);
            MangaRenameJournalRecord? restored = read.Record;
            Assert.NotNull(restored);
            Assert.Equal(MangaRenameJournal.CurrentSchemaVersion, restored.SchemaVersion);
            Assert.Equal("op-1", restored.OperationId);
            Assert.Equal(7, restored.MangaId);
            Assert.Equal(3, restored.LibraryId);
            Assert.Equal("/tmp/library", restored.NotUpscaledRoot);
            Assert.Equal("/tmp/library-upscaled", restored.UpscaledRoot);
            Assert.Equal("Old Series", restored.OldTitle);
            Assert.Equal("New Series", restored.TargetTitle);
            Assert.True(restored.AddOldTitleToOtherTitles);
            Assert.Equal(["Alt"], restored.OldOtherTitles);
            Assert.Equal(MangaRenameJournalPhase.Committing, restored.Phase);
            Assert.False(restored.RollbackRequested);

            MangaRenameJournalChapterEntry chapter = Assert.Single(restored.Chapters);
            Assert.Equal(11, chapter.ChapterId);
            Assert.Equal("Old Series/Chapter 1.cbz", chapter.OldRelativePath);
            Assert.Equal("New Series/Chapter 1.cbz", chapter.NewRelativePath);
            Assert.Equal(
                [
                    MangaRenameJournalAction.BackupCreated,
                    MangaRenameJournalAction.MetadataRewritten,
                    MangaRenameJournalAction.OriginalMoved,
                ],
                chapter.Actions
            );
            Assert.Equal(["/tmp/library/New Series"], chapter.CreatedDirectories);

            // The atomic write must not leave its unique temp sibling behind.
            string[] siblings = Directory.GetFiles(root);
            Assert.Equal(new[] { journalPath }, siblings);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task WriteAsyncOverwritesAnExistingJournalAtomically()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string root = Directory.CreateTempSubdirectory("rename-journal-").FullName;
        try
        {
            string journalPath = MangaRenameJournal.JournalPath(root, "op-1");
            await MangaRenameJournal.WriteAsync(journalPath, SampleRecord("op-1"), ct);
            MangaRenameJournalRecord updated = SampleRecord("op-1");
            updated.Phase = MangaRenameJournalPhase.DbCommitted;
            updated.RollbackRequested = true;
            await MangaRenameJournal.WriteAsync(journalPath, updated, ct);

            MangaRenameJournalReadResult read = await MangaRenameJournal.ReadAsync(journalPath, ct);
            Assert.Equal(MangaRenameJournalReadStatus.Valid, read.Status);
            Assert.Equal(MangaRenameJournalPhase.DbCommitted, read.Record!.Phase);
            Assert.True(read.Record.RollbackRequested);
            Assert.Single(Directory.GetFiles(root));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task ReadAsyncReportsMissingMalformedAndForeignJournalsDistinctly()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string root = Directory.CreateTempSubdirectory("rename-journal-").FullName;
        try
        {
            string missingPath = MangaRenameJournal.JournalPath(root, "op-missing");
            MangaRenameJournalReadResult missing = await MangaRenameJournal.ReadAsync(
                missingPath,
                ct
            );
            Assert.Equal(MangaRenameJournalReadStatus.Missing, missing.Status);
            Assert.Null(missing.Record);

            // Malformed: not JSON at all.
            string malformedPath = Path.Combine(root, MangaRenameJournal.JournalFileName("bad"));
            await File.WriteAllTextAsync(malformedPath, "{not json", ct);
            MangaRenameJournalReadResult malformed = await MangaRenameJournal.ReadAsync(
                malformedPath,
                ct
            );
            Assert.Equal(MangaRenameJournalReadStatus.Malformed, malformed.Status);
            Assert.Contains("malformed", malformed.Error, StringComparison.OrdinalIgnoreCase);

            // Malformed: a phase value the enum does not define.
            string badPhasePath = Path.Combine(root, MangaRenameJournal.JournalFileName("phase"));
            await File.WriteAllTextAsync(
                badPhasePath,
                """
                {"SchemaVersion":1,"OperationId":"phase","MangaId":1,"LibraryId":1,
                 "NotUpscaledRoot":"/tmp","OldTitle":"a","TargetTitle":"b","Phase":"NotAPhase"}
                """,
                ct
            );
            Assert.Equal(
                MangaRenameJournalReadStatus.Malformed,
                (await MangaRenameJournal.ReadAsync(badPhasePath, ct)).Status
            );

            // Malformed: an operation id the file-name rules reject. The id contains a slash, so
            // the file name points one directory level below the root: create it first.
            string badOpIdPath = Path.Combine(
                root,
                MangaRenameJournal.JournalFileName("op/invalid")
            );
            Directory.CreateDirectory(Path.GetDirectoryName(badOpIdPath)!);
            await File.WriteAllTextAsync(
                badOpIdPath,
                """
                {"SchemaVersion":1,"OperationId":"op/invalid","MangaId":1,"LibraryId":1,
                 "NotUpscaledRoot":"/tmp","OldTitle":"a","TargetTitle":"b","Phase":"Prepared"}
                """,
                ct
            );
            MangaRenameJournalReadResult badOpId = await MangaRenameJournal.ReadAsync(
                badOpIdPath,
                ct
            );
            Assert.Equal(MangaRenameJournalReadStatus.Malformed, badOpId.Status);
            Assert.Contains("operation id", badOpId.Error, StringComparison.OrdinalIgnoreCase);

            // Foreign: a future schema version must not be interpreted.
            string foreignVersionPath = Path.Combine(
                root,
                MangaRenameJournal.JournalFileName("future")
            );
            await File.WriteAllTextAsync(
                foreignVersionPath,
                """
                {"SchemaVersion":99,"OperationId":"future","MangaId":1,"LibraryId":1,
                 "NotUpscaledRoot":"/tmp","OldTitle":"a","TargetTitle":"b","Phase":"Prepared"}
                """,
                ct
            );
            MangaRenameJournalReadResult foreignVersion = await MangaRenameJournal.ReadAsync(
                foreignVersionPath,
                ct
            );
            Assert.Equal(MangaRenameJournalReadStatus.Foreign, foreignVersion.Status);
            Assert.Contains(
                "schema version",
                foreignVersion.Error,
                StringComparison.OrdinalIgnoreCase
            );

            // Foreign: the file name does not carry the record's operation id.
            string mismatchedNamePath = Path.Combine(root, ".miwu-manga-rename-journal-other.json");
            await File.WriteAllTextAsync(
                mismatchedNamePath,
                """
                {"SchemaVersion":1,"OperationId":"different","MangaId":1,"LibraryId":1,
                 "NotUpscaledRoot":"/tmp","OldTitle":"a","TargetTitle":"b","Phase":"Prepared"}
                """,
                ct
            );
            MangaRenameJournalReadResult mismatched = await MangaRenameJournal.ReadAsync(
                mismatchedNamePath,
                ct
            );
            Assert.Equal(MangaRenameJournalReadStatus.Foreign, mismatched.Status);
            Assert.Contains("file name does not match", mismatched.Error, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task ReadAsyncRefusesSymbolicLinkJournals()
    {
        Assert.SkipWhen(
            OperatingSystem.IsWindows(),
            "Symbolic links require elevated privileges on Windows."
        );

        CancellationToken ct = TestContext.Current.CancellationToken;
        string root = Directory.CreateTempSubdirectory("rename-journal-").FullName;
        string targetRoot = Directory.CreateTempSubdirectory("rename-journal-target-").FullName;
        string linkPath = Path.Combine(root, MangaRenameJournal.JournalFileName("linked"));
        try
        {
            string realJournal = Path.Combine(
                targetRoot,
                MangaRenameJournal.JournalFileName("linked")
            );
            await MangaRenameJournal.WriteAsync(realJournal, SampleRecord("linked"), ct);
            Directory.CreateSymbolicLink(linkPath, realJournal);

            MangaRenameJournalReadResult read = await MangaRenameJournal.ReadAsync(linkPath, ct);
            Assert.Equal(MangaRenameJournalReadStatus.Foreign, read.Status);
            Assert.Contains("symbolic link", read.Error, StringComparison.OrdinalIgnoreCase);

            // Enumerate must skip the symlinked journal too.
            Assert.Empty(MangaRenameJournal.EnumerateJournalFiles(root));
        }
        finally
        {
            if (File.Exists(linkPath) || Directory.Exists(linkPath))
            {
                File.Delete(linkPath);
            }

            Directory.Delete(root, recursive: true);
            Directory.Delete(targetRoot, recursive: true);
        }
    }

    [Fact]
    public async Task EnumerateJournalFilesReturnsSortedDurableJournalsOnly()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string root = Directory.CreateTempSubdirectory("rename-journal-").FullName;
        try
        {
            await File.WriteAllTextAsync(Path.Combine(root, "chapter.cbz"), "not a journal", ct);
            await File.WriteAllTextAsync(
                Path.Combine(root, ".miwu-rename-backup-op-1-11-orig.cbz"),
                "backup artifact",
                ct
            );
            await File.WriteAllTextAsync(
                Path.Combine(root, ".miwu-manga-rename-journal-notjson.txt"),
                "wrong extension",
                ct
            );
            Directory.CreateDirectory(Path.Combine(root, "nested"));
            await File.WriteAllTextAsync(
                Path.Combine(root, "nested", ".miwu-manga-rename-journal-nested.json"),
                "{}",
                ct
            );

            string second = MangaRenameJournal.JournalPath(root, "op-b");
            string first = MangaRenameJournal.JournalPath(root, "op-a");
            await MangaRenameJournal.WriteAsync(first, SampleRecord("op-a"), ct);
            await MangaRenameJournal.WriteAsync(second, SampleRecord("op-b"), ct);

            IReadOnlyList<string> journals = MangaRenameJournal.EnumerateJournalFiles(root);
            // Ordinal sort: op-a < op-b.
            Assert.Equal(new[] { first, second }, journals);

            Assert.Empty(MangaRenameJournal.EnumerateJournalFiles(Path.Combine(root, "missing")));
            Assert.Empty(MangaRenameJournal.EnumerateJournalFiles(" "));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task ComputeFingerprintMatchesSha256AndLengthOfTheFileBytes()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string root = Directory.CreateTempSubdirectory("rename-journal-").FullName;
        try
        {
            string path = Path.Combine(root, "chapter.cbz");
            byte[] bytes = Encoding.UTF8.GetBytes("durable-bytes");
            await File.WriteAllBytesAsync(path, bytes, ct);

            MangaRenameJournalFingerprint? fingerprint =
                await MangaRenameJournal.ComputeFingerprintAsync(path, ct);
            Assert.NotNull(fingerprint);
            Assert.Equal(
                Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant(),
                fingerprint.Sha256
            );
            Assert.Equal(bytes.Length, fingerprint.Length);

            Assert.Null(
                await MangaRenameJournal.ComputeFingerprintAsync(Path.Combine(root, "nope"), ct)
            );
            Assert.Null(await MangaRenameJournal.ComputeFingerprintAsync(" ", ct));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void FingerprintsMatchOnlyForIdenticalBytes()
    {
        MangaRenameJournalFingerprint a = new() { Sha256 = "ab", Length = 4 };
        MangaRenameJournalFingerprint same = new() { Sha256 = "AB", Length = 4 };
        MangaRenameJournalFingerprint longer = new() { Sha256 = "ab", Length = 5 };
        MangaRenameJournalFingerprint different = new() { Sha256 = "cd", Length = 4 };

        Assert.True(MangaRenameJournal.FingerprintsMatch(a, same));
        Assert.True(MangaRenameJournal.FingerprintsMatch(a, a));
        Assert.True(MangaRenameJournal.FingerprintsMatch(null, null));
        Assert.False(MangaRenameJournal.FingerprintsMatch(a, longer));
        Assert.False(MangaRenameJournal.FingerprintsMatch(a, different));
        Assert.False(MangaRenameJournal.FingerprintsMatch(a, null));
        Assert.False(MangaRenameJournal.FingerprintsMatch(null, a));
    }

    [Fact]
    public void TryDeleteBackupRemovesTheArtifactAndReportsWhetherItIsGone()
    {
        string root = Directory.CreateTempSubdirectory("rename-journal-").FullName;
        try
        {
            string backup = Path.Combine(root, ".miwu-rename-backup-op-1-11-orig.cbz");
            File.WriteAllText(backup, "bytes");

            // A successful delete reports true (the artifact is genuinely gone).
            Assert.True(MangaRenameJournal.TryDeleteBackup(backup, NullLogger.Instance, "op-1"));
            Assert.False(File.Exists(backup));

            // A missing backup and a null path are both no-ops that report success, not failures.
            Assert.True(MangaRenameJournal.TryDeleteBackup(backup, NullLogger.Instance, "op-1"));
            Assert.True(MangaRenameJournal.TryDeleteBackup(null, NullLogger.Instance, "op-1"));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void TryDeleteBackupReportsFalseWhenTheArtifactCannotBeDeleted()
    {
        // Simulating a failed delete needs a parent directory the process cannot write to. That
        // defeats under a root account (or any account with CAP_DAC_OVERRIDE), so the failure
        // path is only asserted when the seal actually holds; the success path above still runs.
        // Windows has no Unix file mode to seal with, so the seal is skipped there.
        string root = Directory.CreateTempSubdirectory("rename-journal-sealed-").FullName;
        try
        {
            string sealedDirectory = Path.Combine(root, "sealed");
            Directory.CreateDirectory(sealedDirectory);
            string backup = Path.Combine(sealedDirectory, ".miwu-rename-backup-op-2-12-orig.cbz");
            File.WriteAllText(backup, "bytes");

            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(
                    sealedDirectory,
                    UnixFileMode.UserRead | UnixFileMode.UserExecute
                );
            }
            try
            {
                bool deleted = MangaRenameJournal.TryDeleteBackup(
                    backup,
                    NullLogger.Instance,
                    "op-2"
                );
                if (File.Exists(backup))
                {
                    // The seal holds: the delete failed and the caller is told so.
                    Assert.False(deleted);
                }
            }
            finally
            {
                if (!OperatingSystem.IsWindows())
                {
                    File.SetUnixFileMode(
                        sealedDirectory,
                        UnixFileMode.UserRead
                            | UnixFileMode.UserWrite
                            | UnixFileMode.UserExecute
                            | UnixFileMode.GroupRead
                            | UnixFileMode.GroupExecute
                            | UnixFileMode.OtherRead
                            | UnixFileMode.OtherExecute
                    );
                }
            }
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
