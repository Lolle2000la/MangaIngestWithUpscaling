using System.Text;
using MangaIngestWithUpscaling.Testing;

namespace MangaIngestWithUpscaling.Tests.Testing;

/// <summary>
/// Builds structurally valid page padding for merge tests that do not care about real image
/// decoding but still pass the strict <c>ChapterArchiveValidator</c> structural / CRC32 checks.
/// The bytes supplied by a test are embedded in a valid container as opaque payload.
/// </summary>
internal static class MergeTestPageFixtures
{
    public static byte[] FromPayload(string entryName, ReadOnlySpan<byte> payload)
    {
        string extension = Path.GetExtension(entryName).ToLowerInvariant();
        if (payload.Length == 0)
        {
            return StructuralImageFixtures.Valid(extension);
        }

        return extension switch
        {
            ".png" or ".jpg" or ".jpeg" or ".webp" => StructuralImageFixtures.WithPayload(
                extension,
                payload
            ),
            _ => StructuralImageFixtures.Valid(extension),
        };
    }

    public static byte[] FromText(string entryName, string text) =>
        FromPayload(entryName, Encoding.UTF8.GetBytes(text));

    /// <summary>
    /// Recovers the test payload embedded by <see cref="FromPayload" />, or returns the raw
    /// bytes when the page was produced by a real encoder fixture instead.
    /// </summary>
    public static byte[] ReadPayload(byte[] pageBytes) =>
        StructuralImageFixtures.TryExtractPayload(pageBytes, out byte[] payload)
            ? payload
            : pageBytes;
}
