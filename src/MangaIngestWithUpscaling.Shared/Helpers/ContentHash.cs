using System.Buffers;
using System.Security.Cryptography;

namespace MangaIngestWithUpscaling.Shared.Helpers;

/// <summary>
///     SHA-256 content fingerprints used by the chapter merge planner and its durable journal.
/// </summary>
public static class ContentHash
{
    /// <summary>Lower-case hexadecimal SHA-256 of the bytes currently readable from the stream.</summary>
    public static string ComputeSha256Hex(Stream stream)
    {
        ArgumentNullException.ThrowIfNull(stream);
        return Convert.ToHexStringLower(SHA256.HashData(stream));
    }

    /// <summary>Lower-case hexadecimal SHA-256 of <paramref name="bytes" />.</summary>
    public static string ComputeSha256Hex(ReadOnlySpan<byte> bytes)
    {
        return Convert.ToHexStringLower(SHA256.HashData(bytes));
    }

    /// <summary>Lower-case hexadecimal SHA-256 of the file at <paramref name="filePath" />.</summary>
    public static async Task<string> ComputeSha256HexAsync(
        string filePath,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        await using FileStream stream = new(
            filePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            81920,
            FileOptions.Asynchronous | FileOptions.SequentialScan
        );
        using IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buffer = ArrayPool<byte>.Shared.Rent(81920);
        try
        {
            int bytesRead;
            while (
                (
                    bytesRead = await stream.ReadAsync(
                        buffer.AsMemory(0, buffer.Length),
                        cancellationToken
                    )
                ) > 0
            )
            {
                hash.AppendData(buffer, 0, bytesRead);
            }

            return Convert.ToHexStringLower(hash.GetHashAndReset());
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <summary>
    ///     True when both hashes are present and describe the same digest. An absent expected hash never
    ///     matches: a caller that needs a fingerprint must not treat unknown bytes as verified.
    /// </summary>
    public static bool Matches(string? expectedHash, string? actualHash) =>
        !string.IsNullOrEmpty(expectedHash)
        && string.Equals(expectedHash, actualHash, StringComparison.OrdinalIgnoreCase);
}
