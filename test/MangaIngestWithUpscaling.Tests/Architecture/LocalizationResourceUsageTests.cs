using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace MangaIngestWithUpscaling.Tests.Architecture;

/// <summary>
/// Guards the other direction of localization resource drift: every key looked up by the live
/// deletion surfaces must actually exist in the resource file and in every shipped culture, and the
/// keys that were moved to the shared resource must not be left behind as orphans in the dialog
/// resource.
/// </summary>
public class LocalizationResourceUsageTests
{
    private static readonly string[] Cultures = ["en-US", "de-DE", "ja-JP"];

    private static readonly string[] MovedSharedDeleteKeys =
    [
        "Error_DeleteChapter",
        "Error_DeleteManga",
        "Error_DeleteFile",
        "Error_RowNotRemoved",
        "Error_MangaRowNotRemoved",
        "Error_NoReason",
        "Error_UnknownFailure",
        "FileKind_Normal",
        "FileKind_Upscaled",
        "FileStatus_PreservedRefused",
        "FileStatus_PreservedForRecovery",
        "FileStatus_Failed",
    ];

    private static readonly string[] RemovedChapterListDeleteKeys =
    [
        "Snackbar_DeleteFile_Failure",
        "Snackbar_DeleteUpscaledFile_Failure",
    ];

    private static readonly Regex LocReference = new(
        @"\bLoc\s*\[\s*""(?<key>[^""]+)""\s*\]",
        RegexOptions.Compiled
    );

    private static readonly Regex SharedLocReference = new(
        @"\bSharedLoc\s*\[\s*""(?<key>[^""]+)""\s*\]",
        RegexOptions.Compiled
    );

    private static readonly Regex ReporterLocalizerReference = new(
        @"\blocalizer\s*\[\s*""(?<key>[^""]+)""\s*\]",
        RegexOptions.Compiled
    );

    [Fact]
    public void EveryKeyReferencedByLiveDeleteSurfacesExistsInEveryCulture()
    {
        string root = FindRepositoryRoot();
        string chapterListSource = Path.Combine(
            root,
            "src/MangaIngestWithUpscaling/Components/MangaManagement/Chapters/ChapterList.razor"
        );
        string deleteMangasDialogSource = Path.Combine(
            root,
            "src/MangaIngestWithUpscaling/Components/MangaManagement/DeleteMangasDialog.razor"
        );
        string deleteReporterSource = Path.Combine(
            root,
            "src/MangaIngestWithUpscaling/Components/MangaManagement/DeleteFailureReporter.cs"
        );

        HashSet<string> chapterListLocReferences = ExtractKeys(
            File.ReadAllText(chapterListSource),
            LocReference
        );
        HashSet<string> chapterListSharedReferences = ExtractKeys(
            File.ReadAllText(chapterListSource),
            SharedLocReference
        );
        HashSet<string> dialogLocReferences = ExtractKeys(
            File.ReadAllText(deleteMangasDialogSource),
            LocReference
        );
        HashSet<string> dialogSharedReferences = ExtractKeys(
            File.ReadAllText(deleteMangasDialogSource),
            SharedLocReference
        );
        HashSet<string> reporterSharedReferences = ExtractKeys(
            File.ReadAllText(deleteReporterSource),
            ReporterLocalizerReference
        );

        Assert.NotEmpty(chapterListLocReferences);
        Assert.NotEmpty(chapterListSharedReferences);
        Assert.NotEmpty(dialogLocReferences);
        Assert.NotEmpty(reporterSharedReferences);

        foreach (string culture in Cultures)
        {
            HashSet<string> chapterListKeys = ReadKeys(
                Path.Combine(
                    root,
                    "src/MangaIngestWithUpscaling/Resources/Components/MangaManagement/Chapters",
                    $"ChapterList.{culture}.resx"
                )
            );
            HashSet<string> dialogKeys = ReadKeys(
                Path.Combine(
                    root,
                    "src/MangaIngestWithUpscaling/Resources/Components/MangaManagement",
                    $"DeleteMangasDialog.{culture}.resx"
                )
            );
            HashSet<string> sharedKeys = ReadKeys(
                Path.Combine(
                    root,
                    "src/MangaIngestWithUpscaling.Shared/Resources",
                    $"SharedResource.{culture}.resx"
                )
            );

            AssertAllPresent(
                $"ChapterList.{culture}.resx",
                chapterListKeys,
                chapterListLocReferences
            );
            AssertAllPresent(
                $"SharedResource.{culture}.resx (ChapterList)",
                sharedKeys,
                chapterListSharedReferences
            );
            AssertAllPresent($"DeleteMangasDialog.{culture}.resx", dialogKeys, dialogLocReferences);
            AssertAllPresent(
                $"SharedResource.{culture}.resx (DeleteMangasDialog)",
                sharedKeys,
                dialogSharedReferences
            );
            AssertAllPresent(
                $"SharedResource.{culture}.resx (DeleteFailureReporter)",
                sharedKeys,
                reporterSharedReferences
            );
        }
    }

    [Fact]
    public void MovedSharedDeleteKeysExistInEveryCultureAndAreReferenced()
    {
        string root = FindRepositoryRoot();
        string reporterSource = Path.Combine(
            root,
            "src/MangaIngestWithUpscaling/Components/MangaManagement/DeleteFailureReporter.cs"
        );
        string chapterListSource = Path.Combine(
            root,
            "src/MangaIngestWithUpscaling/Components/MangaManagement/Chapters/ChapterList.razor"
        );
        HashSet<string> referencedKeys = ExtractKeys(
            File.ReadAllText(reporterSource),
            ReporterLocalizerReference
        );
        referencedKeys.UnionWith(
            ExtractKeys(File.ReadAllText(chapterListSource), SharedLocReference)
        );

        foreach (string culture in Cultures)
        {
            HashSet<string> sharedKeys = ReadKeys(
                Path.Combine(
                    root,
                    "src/MangaIngestWithUpscaling.Shared/Resources",
                    $"SharedResource.{culture}.resx"
                )
            );
            foreach (string key in MovedSharedDeleteKeys)
            {
                Assert.True(
                    sharedKeys.Contains(key),
                    $"SharedResource.{culture}.resx is missing moved delete key '{key}'."
                );
                Assert.True(
                    referencedKeys.Contains(key),
                    $"Moved delete key '{key}' is not referenced by DeleteFailureReporter or the live chapter list."
                );
            }
        }
    }

    [Fact]
    public void DeleteMangasDialogResourceHasOnlyKeysReferencedByItsMarkup()
    {
        string root = FindRepositoryRoot();
        string dialogSource = Path.Combine(
            root,
            "src/MangaIngestWithUpscaling/Components/MangaManagement/DeleteMangasDialog.razor"
        );
        HashSet<string> referencedKeys = ExtractKeys(File.ReadAllText(dialogSource), LocReference);

        foreach (string culture in Cultures)
        {
            HashSet<string> dialogKeys = ReadKeys(
                Path.Combine(
                    root,
                    "src/MangaIngestWithUpscaling/Resources/Components/MangaManagement",
                    $"DeleteMangasDialog.{culture}.resx"
                )
            );
            Assert.NotEmpty(dialogKeys);
            Assert.All(MovedSharedDeleteKeys, key =>
                Assert.False(
                    dialogKeys.Contains(key),
                    $"DeleteMangasDialog.{culture}.resx still contains moved shared key '{key}'."
                )
            );
            AssertAllPresent($"DeleteMangasDialog.{culture}.resx", dialogKeys, referencedKeys);
        }
    }

    [Fact]
    public void RemovedChapterListDeleteKeysAreAbsentFromResourcesAndSource()
    {
        string root = FindRepositoryRoot();
        string chapterListSourcePath = Path.Combine(
            root,
            "src/MangaIngestWithUpscaling/Components/MangaManagement/Chapters/ChapterList.razor"
        );
        string chapterListSource = File.ReadAllText(chapterListSourcePath);

        foreach (string culture in Cultures)
        {
            HashSet<string> chapterListKeys = ReadKeys(
                Path.Combine(
                    root,
                    "src/MangaIngestWithUpscaling/Resources/Components/MangaManagement/Chapters",
                    $"ChapterList.{culture}.resx"
                )
            );
            foreach (string key in RemovedChapterListDeleteKeys)
            {
                Assert.False(
                    chapterListKeys.Contains(key),
                    $"ChapterList.{culture}.resx still contains obsolete delete key '{key}'."
                );
                Assert.DoesNotContain(key, chapterListSource, StringComparison.Ordinal);
            }
        }
    }

    private static void AssertAllPresent(
        string resourceName,
        HashSet<string> availableKeys,
        HashSet<string> referencedKeys
    )
    {
        List<string> missing = referencedKeys
            .Where(key => !availableKeys.Contains(key))
            .OrderBy(key => key, StringComparer.Ordinal)
            .ToList();
        Assert.True(
            missing.Count == 0,
            $"{resourceName} is missing referenced keys: {string.Join(", ", missing)}"
        );
    }

    private static HashSet<string> ExtractKeys(string source, Regex pattern)
    {
        return pattern
            .Matches(source)
            .Select(match => match.Groups["key"].Value)
            .ToHashSet(StringComparer.Ordinal);
    }

    private static HashSet<string> ReadKeys(string file)
    {
        XDocument document = XDocument.Load(file);
        return document
            .Root!.Elements("data")
            .Select(element => element.Attribute("name")?.Value)
            .Where(name => !string.IsNullOrEmpty(name))
            .Select(name => name!)
            .ToHashSet(StringComparer.Ordinal);
    }

    private static string FindRepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            if (File.Exists(Path.Combine(directory.FullName, "MangaIngestWithUpscaling.sln")))
            {
                return directory.FullName;
            }

            directory = directory.Parent;
        }

        throw new InvalidOperationException(
            "Could not locate the repository root (MangaIngestWithUpscaling.sln) from "
                + AppContext.BaseDirectory
        );
    }
}
