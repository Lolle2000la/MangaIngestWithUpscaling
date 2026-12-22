using System.Globalization;
using System.Text.RegularExpressions;
using MangaIngestWithUpscaling.Shared.Services.ChapterRecognition;

namespace MangaIngestWithUpscaling.Helpers;

/// <summary>
/// Helper class for extracting and working with chapter numbers from filenames and titles
/// </summary>
public static partial class ChapterNumberHelper
{
    /// <summary>Step between consecutive chapter parts (e.g. 22.1 to 22.2).</summary>
    public const decimal ChapterPartIncrement = 0.1m;

    /// <summary>
    ///     Tolerance used when comparing parsed chapter numbers. Decimal arithmetic is exact for the
    ///     values involved here, but legacy callers compare values that may have accumulated rounding.
    /// </summary>
    public const decimal DecimalComparisonTolerance = 0.001m;

    /// <summary>
    ///     Parses a chapter number using the invariant culture, regardless of the current UI/thread
    ///     culture. A culture such as de-DE treats a dot as a group separator and would otherwise read
    ///     "5.1" as 51, silently turning a chapter part into a different chapter.
    /// </summary>
    public static bool TryParseChapterNumber(string? text, out decimal number)
    {
        number = 0m;
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        return decimal.TryParse(
            text.Trim(),
            NumberStyles.AllowDecimalPoint | NumberStyles.AllowLeadingSign,
            CultureInfo.InvariantCulture,
            out number
        );
    }

    /// <summary>Formats a chapter number for storage/comparison using the invariant culture.</summary>
    public static string FormatChapterNumber(decimal number) =>
        number.ToString(CultureInfo.InvariantCulture);

    /// <summary>Extracts a base number (floor of the parsed chapter number) as an invariant string.</summary>
    public static bool TryGetBaseChapterNumber(string? chapterNumber, out string baseNumber)
    {
        if (!TryParseChapterNumber(chapterNumber, out decimal number))
        {
            baseNumber = string.Empty;
            return false;
        }

        baseNumber = FormatChapterNumber(Math.Floor(number));
        return true;
    }

    /// <summary>Extracts a base number as a decimal (floor of the parsed chapter number).</summary>
    public static bool TryGetBaseNumber(string? chapterNumber, out decimal baseNumber)
    {
        if (!TryParseChapterNumber(chapterNumber, out decimal number))
        {
            baseNumber = 0m;
            return false;
        }

        baseNumber = Math.Floor(number);
        return true;
    }

    /// <summary>True when <paramref name="number" /> is the base chapter itself.</summary>
    public static bool IsChapterBase(decimal number, decimal baseNumber) =>
        Math.Abs(number - baseNumber) < DecimalComparisonTolerance;

    /// <summary>
    ///     True when <paramref name="chapterNumber" /> is a single-decimal-digit part of
    ///     <paramref name="baseNumber" /> (for example "2.3" for base "2", but not "2", "2.0" or
    ///     "2.10").
    /// </summary>
    public static bool IsChapterPartNumber(string? chapterNumber, string? baseNumber)
    {
        if (
            !TryParseChapterNumber(chapterNumber, out decimal fullNumber)
            || !TryParseChapterNumber(baseNumber, out decimal baseNum)
            || chapterNumber is null
        )
        {
            return false;
        }

        string trimmed = chapterNumber.Trim();
        decimal decimalPart = fullNumber - baseNum;
        if (decimalPart <= 0 || decimalPart >= 1)
        {
            return false;
        }

        int dotIndex = trimmed.IndexOf('.', StringComparison.Ordinal);
        if (dotIndex <= 0 || dotIndex >= trimmed.Length - 1)
        {
            return false;
        }

        string decimalPartStr = trimmed[(dotIndex + 1)..];
        return decimalPartStr.Length == 1
            && char.IsDigit(decimalPartStr[0])
            && decimalPartStr != "0";
    }

    /// <summary>True when a consecutive chapter-part sequence may start at <paramref name="number" />.</summary>
    public static bool IsValidSequenceStart(decimal number, decimal baseNumber) =>
        IsChapterBase(number, baseNumber)
        || Math.Abs(number - (baseNumber + ChapterPartIncrement)) < DecimalComparisonTolerance;

    /// <summary>
    ///     True when <paramref name="current" /> directly follows <paramref name="previous" /> in a
    ///     chapter-part sequence for <paramref name="baseNumber" />. After the base chapter either
    ///     base+0.1 or the legacy base+0.2 special case is accepted; afterwards only +0.1.
    /// </summary>
    public static bool IsNextInConsecutiveSequence(
        decimal previous,
        decimal current,
        decimal baseNumber
    )
    {
        if (IsChapterBase(previous, baseNumber))
        {
            return Math.Abs(current - (baseNumber + ChapterPartIncrement))
                    < DecimalComparisonTolerance
                || Math.Abs(current - (baseNumber + (ChapterPartIncrement * 2)))
                    < DecimalComparisonTolerance;
        }

        return Math.Abs(current - (previous + ChapterPartIncrement)) < DecimalComparisonTolerance;
    }

    /// <summary>
    ///     Counts the leading consecutive chapter-part sequence of an ascending, duplicate-free list
    ///     starting at the base chapter or base+0.1 and stopping at the first gap or invalid start.
    /// </summary>
    public static int CountLeadingConsecutiveParts(
        IReadOnlyList<decimal> sortedNumbers,
        decimal baseNumber
    )
    {
        if (sortedNumbers.Count == 0 || !IsValidSequenceStart(sortedNumbers[0], baseNumber))
        {
            return 0;
        }

        int count = 1;
        for (int i = 1; i < sortedNumbers.Count; i++)
        {
            if (!IsNextInConsecutiveSequence(sortedNumbers[i - 1], sortedNumbers[i], baseNumber))
            {
                break;
            }

            count++;
        }

        return count;
    }

    /// <summary>
    ///     True when no known chapter number has a base (floor) greater than
    ///     <paramref name="baseNumber" />, matching the existing "latest chapter is not merged" rule.
    /// </summary>
    public static bool IsLatestChapterBase(
        decimal baseNumber,
        IEnumerable<string?> allChapterNumbers
    )
    {
        foreach (string? chapterNumber in allChapterNumbers)
        {
            if (
                TryParseChapterNumber(chapterNumber, out decimal number)
                && Math.Floor(number) > baseNumber
            )
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    ///     Replaces the first chapter number in <paramref name="text" /> with
    ///     <paramref name="baseChapterNumber" /> using the existing chapter-number regex.
    /// </summary>
    public static string ReplaceChapterNumberWithBase(string text, string baseChapterNumber)
    {
        return ChapterNumberRegex()
            .Replace(text, match =>
                match.Value.Replace(
                    match.Groups["num"].Value
                        + (
                            string.IsNullOrEmpty(match.Groups["subnum"].Value)
                                ? ""
                                : "." + match.Groups["subnum"].Value
                        ),
                    baseChapterNumber
                )
            );
    }

    /// <summary>
    ///     Generates the merged archive file name from the first part's file name, preserving its
    ///     extension and replacing its chapter number with the base number.
    /// </summary>
    public static string GenerateMergedFileName(string firstPartFileName, string baseChapterNumber)
    {
        string extension = Path.GetExtension(firstPartFileName);
        string nameWithoutExtension = Path.GetFileNameWithoutExtension(firstPartFileName);
        string baseFileName = ReplaceChapterNumberWithBase(nameWithoutExtension, baseChapterNumber);
        return $"{baseFileName}{extension}";
    }

    /// <summary>
    ///     Extracts the chapter number from a <see cref="FoundChapter" />: metadata number first, then
    ///     the chapter title, then the file name.
    /// </summary>
    public static string? ExtractChapterNumber(FoundChapter chapter)
    {
        if (!string.IsNullOrEmpty(chapter.Metadata.Number))
        {
            return chapter.Metadata.Number;
        }

        if (!string.IsNullOrEmpty(chapter.Metadata.ChapterTitle))
        {
            Match titleMatch = ChapterNumberRegex().Match(chapter.Metadata.ChapterTitle);
            if (titleMatch.Success)
            {
                string num = titleMatch.Groups["num"].Value;
                string subnum = titleMatch.Groups["subnum"].Value;
                return string.IsNullOrEmpty(subnum) ? num : $"{num}.{subnum}";
            }
        }

        Match fileMatch = ChapterNumberRegex().Match(chapter.FileName);
        if (fileMatch.Success)
        {
            string num = fileMatch.Groups["num"].Value;
            string subnum = fileMatch.Groups["subnum"].Value;
            return string.IsNullOrEmpty(subnum) ? num : $"{num}.{subnum}";
        }

        return null;
    }

    /// <summary>
    /// Extracts the chapter number from a filename or title string
    /// </summary>
    /// <param name="text">The filename or title to extract the chapter number from</param>
    /// <returns>The chapter number as a string, or null if no chapter number is found</returns>
    public static string? ExtractChapterNumber(string text)
    {
        Match match = ChapterNumberRegex().Match(text);
        if (match.Success)
        {
            string mainNumber = match.Groups["num"].Value;
            string subNumber = match.Groups["subnum"].Value;

            if (!string.IsNullOrEmpty(subNumber))
            {
                return $"{mainNumber}.{subNumber}";
            }

            return mainNumber;
        }

        // Also try a simpler pattern that just looks for numbers
        Match simpleMatch = SimpleNumberRegex().Match(text);
        if (simpleMatch.Success)
        {
            return simpleMatch.Groups[1].Value;
        }

        return null;
    }

    /// <summary>
    /// Comprehensive regex for extracting chapter numbers from various languages and formats
    /// </summary>
    [GeneratedRegex(
        @"
               # Group 1: Latin, Cyrillic & similar alphabets
               (?:
                 # Core English, German, Russian
                 ch(?:apter)?\.? | kapitel | glava | file | ep(?:isode|\.)?

                 # Romance Languages
                 | cap(?:[íi]tulo|itol|\.)? | chap(?:itre|\.)?

                 # Eastern European Languages
                 | rozdział | kapitola | fejezet | poglavlje | розділ

                 # South-East Asian Languages (Latin script)
                 | chương | bab | kabanata
               )
               \s*(?<num>\d+)(?:[.-](?<subnum>\d+))?


               # Group 2: CJK (Chinese, Japanese, Korean)
               | (?:第|제)
               \s*(?<num>\d+)(?:[.-](?<subnum>\d+))?
               \s*(?:話|章|话|화|장)?


               # Group 3: Other SEA Scripts (Thai, Burmese)
               | (?:บทที่|အခန်း)
               \s*(?<num>\d+)(?:[.-](?<subnum>\d+))?
               ",
        RegexOptions.IgnoreCase | RegexOptions.IgnorePatternWhitespace
    )]
    public static partial Regex ChapterNumberRegex();

    /// <summary>
    /// Simple fallback regex for extracting numeric patterns
    /// </summary>
    [GeneratedRegex(@"(\d+(?:\.\d+)?)")]
    private static partial Regex SimpleNumberRegex();
}
