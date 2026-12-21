namespace MangaIngestWithUpscaling.Shared.Services.ChapterRecognition;

/// <summary>
/// Optional counters for the strict page-validation path, used by tests to prove that the
/// entropy scanner consumes buffered chunks in O(chunks + markers) work rather than touching
/// the payload byte by byte. Progress callbacks alone cannot discriminate the two: they fire
/// once per buffered refill no matter how the buffered chunk is then consumed.
/// </summary>
internal sealed class PageValidationTelemetry
{
    /// <summary>Number of actual read calls made against the underlying entry stream.</summary>
    public int UnderlyingStreamReadCalls { get; private set; }

    /// <summary>Number of single-byte reads served from the buffered entry stream.</summary>
    public int ByteReadCalls { get; private set; }

    /// <summary>Number of span reads served from the buffered entry stream.</summary>
    public int ReadCalls { get; private set; }

    /// <summary>Number of non-zero consumes of a buffered chunk returned by the scanner.</summary>
    public int BufferConsumeCalls { get; private set; }

    internal void RecordUnderlyingStreamRead() => UnderlyingStreamReadCalls++;

    internal void RecordByteRead() => ByteReadCalls++;

    internal void RecordRead() => ReadCalls++;

    internal void RecordBufferConsume() => BufferConsumeCalls++;
}
