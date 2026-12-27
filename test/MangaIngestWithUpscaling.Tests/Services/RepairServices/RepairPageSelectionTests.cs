using System.IO.Compression;
using System.Text;
using MangaIngestWithUpscaling.Services.RepairServices;
using MangaIngestWithUpscaling.Shared.Services.MetadataHandling;

namespace MangaIngestWithUpscaling.Tests.Services.RepairServices;

/// <summary>
/// Guards the forced-page resolution of a legacy colour-route repair: forced pages may only
/// redirect the existing difference (never invent pages or touch an archive), every archive the
/// pairing cannot reason about safely must fail the repair with a reason, and a corrupt or
/// unreadable zip must propagate rather than masquerade as a resolved selection.
/// </summary>
public class RepairPageSelectionTests
{
    [Fact]
    [Trait("Category", "Unit")]
    public async Task ResolveAsync_AppendsDistinctForcedStemsAfterTheMissingPages()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string source = CreateCbz(
            ("001.jpg", "original 001"),
            ("002.jpg", "original 002"),
            ("003.jpg", "original 003")
        );
        string upscaled = CreateCbz(
            ("001.webp", "upscaled 001"),
            ("002.webp", "upscaled 002"),
            ("extra.png", "extra page")
        );
        try
        {
            var differences = new PageDifferenceResult(["003"], ["extra"]);

            // Payload order is deliberately not ordinal, and "003" is forced twice: the forced
            // stems must be distinct and ordinal regardless.
            RepairPageSelectionResult result = await RepairPageSelection.ResolveAsync(
                differences,
                source,
                upscaled,
                [
                    new ForcedRepairPage
                    {
                        SourceEntryName = "002.jpg",
                        OutputEntryName = "002.webp",
                    },
                    new ForcedRepairPage
                    {
                        SourceEntryName = "001.jpg",
                        OutputEntryName = "001.webp",
                    },
                    new ForcedRepairPage
                    {
                        SourceEntryName = "001.jpg",
                        OutputEntryName = "001.webp",
                    },
                ],
                ct
            );

            Assert.Null(result.FailureReason);
            // The genuinely missing page stays first; the forced stems join it, ordinal.
            Assert.Equal(["003", "001", "002"], result.Differences.MissingPages);
            Assert.Equal(["001", "002"], result.ForcedStems);
            // Extra pages and the read flags carry over untouched.
            Assert.Equal(["extra"], result.Differences.ExtraPages);
            Assert.False(result.Differences.Corrupt);
            Assert.False(result.Differences.ReadFailed);
        }
        finally
        {
            File.Delete(source);
            File.Delete(upscaled);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ResolveAsync_DoesNotDuplicateAForcedStemAlreadyMissing()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string source = CreateCbz(("001.jpg", "original 001"));
        string upscaled = CreateCbz(("001.webp", "upscaled 001"));
        try
        {
            // The difference deliberately claims 001 missing even though both archives hold it;
            // the resolution must not append the stem a second time.
            var differences = new PageDifferenceResult(["001"], []);

            RepairPageSelectionResult result = await RepairPageSelection.ResolveAsync(
                differences,
                source,
                upscaled,
                [
                    new ForcedRepairPage
                    {
                        SourceEntryName = "001.jpg",
                        OutputEntryName = "001.webp",
                    },
                ],
                ct
            );

            Assert.Null(result.FailureReason);
            Assert.Equal(["001"], result.Differences.MissingPages);
            Assert.Equal(["001"], result.ForcedStems);
        }
        finally
        {
            File.Delete(source);
            File.Delete(upscaled);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ResolveAsync_WithoutForcedPages_ReturnsTheSameInstanceWithoutOpeningArchives()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        // Paths that do not exist prove neither archive is opened on this path.
        string missingSource = Path.Combine(
            Path.GetTempPath(),
            $"repair-selection-missing-source-{Guid.NewGuid():N}.cbz"
        );
        string missingUpscaled = Path.Combine(
            Path.GetTempPath(),
            $"repair-selection-missing-upscaled-{Guid.NewGuid():N}.cbz"
        );
        var differences = new PageDifferenceResult(["001"], ["extra"]);

        RepairPageSelectionResult nullForced = await RepairPageSelection.ResolveAsync(
            differences,
            missingSource,
            missingUpscaled,
            null,
            ct
        );
        Assert.Same(differences, nullForced.Differences);
        Assert.Empty(nullForced.ForcedStems);
        Assert.Null(nullForced.FailureReason);

        RepairPageSelectionResult emptyForced = await RepairPageSelection.ResolveAsync(
            differences,
            missingSource,
            missingUpscaled,
            [],
            ct
        );
        Assert.Same(differences, emptyForced.Differences);
        Assert.Empty(emptyForced.ForcedStems);
        Assert.Null(emptyForced.FailureReason);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ResolveAsync_WhenForcedSourceEntryIsAbsent_FailsWithoutModifyingTheDifference()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string source = CreateCbz(("001.jpg", "original 001"));
        string upscaled = CreateCbz(("001.webp", "upscaled 001"));
        try
        {
            var differences = new PageDifferenceResult([], []);

            RepairPageSelectionResult result = await RepairPageSelection.ResolveAsync(
                differences,
                source,
                upscaled,
                [
                    new ForcedRepairPage
                    {
                        SourceEntryName = "999.jpg",
                        OutputEntryName = "001.webp",
                    },
                ],
                ct
            );

            Assert.Same(differences, result.Differences);
            Assert.Empty(result.ForcedStems);
            Assert.Contains("absent", result.FailureReason, StringComparison.Ordinal);
            Assert.Contains("999.jpg", result.FailureReason, StringComparison.Ordinal);
        }
        finally
        {
            File.Delete(source);
            File.Delete(upscaled);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ResolveAsync_MatchesForcedEntryNamesOrdinalExactly()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string source = CreateCbz(("001.jpg", "original 001"));
        string upscaled = CreateCbz(("001.webp", "upscaled 001"));
        try
        {
            var differences = new PageDifferenceResult([], []);

            // The archive holds "001.jpg"; the payload's "001.JPG" is a different entry name and
            // must not pair with it.
            RepairPageSelectionResult result = await RepairPageSelection.ResolveAsync(
                differences,
                source,
                upscaled,
                [
                    new ForcedRepairPage
                    {
                        SourceEntryName = "001.JPG",
                        OutputEntryName = "001.webp",
                    },
                ],
                ct
            );

            Assert.Same(differences, result.Differences);
            Assert.Empty(result.ForcedStems);
            Assert.Contains("absent", result.FailureReason, StringComparison.Ordinal);
        }
        finally
        {
            File.Delete(source);
            File.Delete(upscaled);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ResolveAsync_WhenForcedOutputEntryIsAbsent_Fails()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string source = CreateCbz(("001.jpg", "original 001"));
        string upscaled = CreateCbz(("002.webp", "upscaled 002"));
        try
        {
            var differences = new PageDifferenceResult([], []);

            RepairPageSelectionResult result = await RepairPageSelection.ResolveAsync(
                differences,
                source,
                upscaled,
                [
                    new ForcedRepairPage
                    {
                        SourceEntryName = "001.jpg",
                        OutputEntryName = "001.webp",
                    },
                ],
                ct
            );

            Assert.Same(differences, result.Differences);
            Assert.Empty(result.ForcedStems);
            Assert.Contains("absent", result.FailureReason, StringComparison.Ordinal);
            Assert.Contains("001.webp", result.FailureReason, StringComparison.Ordinal);
        }
        finally
        {
            File.Delete(source);
            File.Delete(upscaled);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ResolveAsync_WhenForcedStemsDescribeDifferentPages_Fails()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string source = CreateCbz(("001.jpg", "original 001"));
        string upscaled = CreateCbz(("002.webp", "upscaled 002"));
        try
        {
            var differences = new PageDifferenceResult([], []);

            // Both entries exist, but they name different pages: pairing them would re-upscale
            // the wrong bytes under the wrong name.
            RepairPageSelectionResult result = await RepairPageSelection.ResolveAsync(
                differences,
                source,
                upscaled,
                [
                    new ForcedRepairPage
                    {
                        SourceEntryName = "001.jpg",
                        OutputEntryName = "002.webp",
                    },
                ],
                ct
            );

            Assert.Same(differences, result.Differences);
            Assert.Empty(result.ForcedStems);
            Assert.Contains("different pages", result.FailureReason, StringComparison.Ordinal);
        }
        finally
        {
            File.Delete(source);
            File.Delete(upscaled);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ResolveAsync_WhenForcedEntryNameIsEmpty_Fails()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string source = CreateCbz(("001.jpg", "original 001"));
        string upscaled = CreateCbz(("001.webp", "upscaled 001"));
        try
        {
            var differences = new PageDifferenceResult([], []);

            RepairPageSelectionResult result = await RepairPageSelection.ResolveAsync(
                differences,
                source,
                upscaled,
                [new ForcedRepairPage { SourceEntryName = " ", OutputEntryName = "001.webp" }],
                ct
            );

            Assert.Same(differences, result.Differences);
            Assert.Empty(result.ForcedStems);
            Assert.Contains(
                "missing an archive entry name",
                result.FailureReason,
                StringComparison.Ordinal
            );
        }
        finally
        {
            File.Delete(source);
            File.Delete(upscaled);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ResolveAsync_WhenSourceArchiveCarriesANestedPageEntry_Fails()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string source = CreateCbz(("pages/001.jpg", "original 001"), ("002.jpg", "original 002"));
        string upscaled = CreateCbz(("001.webp", "upscaled 001"), ("002.webp", "upscaled 002"));
        try
        {
            var differences = new PageDifferenceResult([], []);

            RepairPageSelectionResult result = await RepairPageSelection.ResolveAsync(
                differences,
                source,
                upscaled,
                [
                    new ForcedRepairPage
                    {
                        SourceEntryName = "002.jpg",
                        OutputEntryName = "002.webp",
                    },
                ],
                ct
            );

            Assert.Same(differences, result.Differences);
            Assert.Empty(result.ForcedStems);
            Assert.Contains("nested", result.FailureReason, StringComparison.Ordinal);
        }
        finally
        {
            File.Delete(source);
            File.Delete(upscaled);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ResolveAsync_WhenUpscaledArchiveCarriesDuplicateStems_Fails()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string source = CreateCbz(("001.jpg", "original 001"));
        string upscaled = CreateCbz(
            ("001.webp", "upscaled 001"),
            ("001.png", "upscaled 001 duplicate")
        );
        try
        {
            var differences = new PageDifferenceResult([], []);

            RepairPageSelectionResult result = await RepairPageSelection.ResolveAsync(
                differences,
                source,
                upscaled,
                [
                    new ForcedRepairPage
                    {
                        SourceEntryName = "001.jpg",
                        OutputEntryName = "001.webp",
                    },
                ],
                ct
            );

            Assert.Same(differences, result.Differences);
            Assert.Empty(result.ForcedStems);
            Assert.Contains("duplicate", result.FailureReason, StringComparison.Ordinal);
        }
        finally
        {
            File.Delete(source);
            File.Delete(upscaled);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ResolveAsync_WhenSourceArchiveIsCorrupt_ThrowsInvalidDataException()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string source = Path.Combine(
            Path.GetTempPath(),
            $"repair-selection-corrupt-{Guid.NewGuid():N}.cbz"
        );
        await File.WriteAllBytesAsync(source, "not a zip archive"u8.ToArray(), ct);
        string upscaled = CreateCbz(("001.webp", "upscaled 001"));
        try
        {
            // A corrupt archive must propagate as the zip layer's own failure, never resolve as a
            // selection (and never read as "no differences").
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                RepairPageSelection.ResolveAsync(
                    new PageDifferenceResult([], []),
                    source,
                    upscaled,
                    [
                        new ForcedRepairPage
                        {
                            SourceEntryName = "001.jpg",
                            OutputEntryName = "001.webp",
                        },
                    ],
                    ct
                )
            );
        }
        finally
        {
            File.Delete(source);
            File.Delete(upscaled);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ResolveAsync_WhenCancelled_ThrowsOperationCanceledException()
    {
        string source = CreateCbz(("001.jpg", "original 001"));
        string upscaled = CreateCbz(("001.webp", "upscaled 001"));
        try
        {
            using var cancelled = new CancellationTokenSource();
            await cancelled.CancelAsync();

            await Assert.ThrowsAsync<OperationCanceledException>(() =>
                RepairPageSelection.ResolveAsync(
                    new PageDifferenceResult([], []),
                    source,
                    upscaled,
                    [
                        new ForcedRepairPage
                        {
                            SourceEntryName = "001.jpg",
                            OutputEntryName = "001.webp",
                        },
                    ],
                    cancelled.Token
                )
            );
        }
        finally
        {
            File.Delete(source);
            File.Delete(upscaled);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ResolveAsync_NeverModifiesTheArchives()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string source = CreateCbz(("001.jpg", "original 001"), ("002.jpg", "original 002"));
        string upscaled = CreateCbz(("001.webp", "upscaled 001"), ("002.webp", "upscaled 002"));
        try
        {
            byte[] sourceBytes = File.ReadAllBytes(source);
            byte[] upscaledBytes = File.ReadAllBytes(upscaled);

            RepairPageSelectionResult result = await RepairPageSelection.ResolveAsync(
                new PageDifferenceResult([], []),
                source,
                upscaled,
                [
                    new ForcedRepairPage
                    {
                        SourceEntryName = "001.jpg",
                        OutputEntryName = "001.webp",
                    },
                    new ForcedRepairPage
                    {
                        SourceEntryName = "002.jpg",
                        OutputEntryName = "002.webp",
                    },
                ],
                ct
            );

            Assert.Null(result.FailureReason);
            Assert.Equal(["001", "002"], result.ForcedStems);
            Assert.Equal(sourceBytes, File.ReadAllBytes(source));
            Assert.Equal(upscaledBytes, File.ReadAllBytes(upscaled));
        }
        finally
        {
            File.Delete(source);
            File.Delete(upscaled);
        }
    }

    private static string CreateCbz(params (string Name, string Content)[] entries)
    {
        string path = Path.Combine(Path.GetTempPath(), $"repair-selection-{Guid.NewGuid():N}.cbz");
        using FileStream stream = File.Create(path);
        using var archive = new ZipArchive(stream, ZipArchiveMode.Create);
        foreach ((string name, string content) in entries)
        {
            ZipArchiveEntry entry = archive.CreateEntry(name);
            using Stream entryStream = entry.Open();
            entryStream.Write(Encoding.UTF8.GetBytes(content));
        }

        return path;
    }
}
