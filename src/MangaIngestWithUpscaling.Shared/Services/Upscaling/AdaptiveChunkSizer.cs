namespace MangaIngestWithUpscaling.Shared.Services.Upscaling;

/// <summary>
/// Tracks observed transfer throughput with an exponentially weighted moving average (EWMA) and
/// selects a power-of-two gRPC streaming chunk size. Smaller chunks improve interleaving and drain
/// latency on slow WAN links, while larger chunks reduce framing and syscall overhead on fast LAN links.
/// </summary>
public sealed class AdaptiveChunkSizer
{
    public const int MinChunkBytes = 128 * 1024;
    public const int DefaultChunkBytes = 256 * 1024;
    public const int MaxChunkBytes = 1024 * 1024;

    private const int MinFixedChunkBytes = 16 * 1024;
    private const int MaxFixedChunkBytes = 4 * 1024 * 1024;

    private const double EwmaAlpha = 0.3;
    private const double FiveMiBPerSecond = 5.0 * 1024 * 1024;
    private const double TwentyFiveMiBPerSecond = 25.0 * 1024 * 1024;
    private const double EightyMiBPerSecond = 80.0 * 1024 * 1024;

    private readonly bool _isFixed;
    private readonly Lock _gate = new();
    private bool _hasSample;
    private double _ewmaBytesPerSecond;
    private int _currentChunkBytes;

    /// <summary>
    /// Initializes a new instance of <see cref="AdaptiveChunkSizer"/>.
    /// </summary>
    /// <param name="fixedChunkBytes">
    /// Optional fixed chunk size override in bytes. When positive, adaptive sizing is disabled and
    /// the value is clamped to <c>[16 KiB, 4 MiB]</c>. When <see langword="null"/> or non-positive,
    /// adaptive sizing operates within <c>[MinChunkBytes, MaxChunkBytes]</c> starting at
    /// <see cref="DefaultChunkBytes"/>.
    /// </param>
    public AdaptiveChunkSizer(int? fixedChunkBytes = null)
    {
        if (fixedChunkBytes is > 0)
        {
            _isFixed = true;
            _currentChunkBytes = Math.Clamp(
                fixedChunkBytes.Value,
                MinFixedChunkBytes,
                MaxFixedChunkBytes
            );
        }
        else
        {
            _isFixed = false;
            _currentChunkBytes = DefaultChunkBytes;
        }
    }

    /// <summary>
    /// Gets the currently selected chunk size in bytes.
    /// </summary>
    public int CurrentChunkBytes => Volatile.Read(ref _currentChunkBytes);

    /// <summary>
    /// Records a completed transfer sample and updates <see cref="CurrentChunkBytes"/>.
    /// Ignored when using a fixed chunk size, or when <paramref name="bytes"/> or
    /// <paramref name="elapsed"/> is not positive.
    /// </summary>
    /// <param name="bytes">Number of bytes transferred.</param>
    /// <param name="elapsed">Duration of the transfer.</param>
    public void RecordTransfer(int bytes, TimeSpan elapsed)
    {
        if (_isFixed || bytes <= 0 || elapsed <= TimeSpan.Zero)
        {
            return;
        }

        double bytesPerSecond = bytes / elapsed.TotalSeconds;
        if (!double.IsFinite(bytesPerSecond))
        {
            return;
        }

        lock (_gate)
        {
            if (!_hasSample)
            {
                _ewmaBytesPerSecond = bytesPerSecond;
                _hasSample = true;
            }
            else
            {
                _ewmaBytesPerSecond =
                    (EwmaAlpha * bytesPerSecond) + ((1.0 - EwmaAlpha) * _ewmaBytesPerSecond);
            }

            int nextChunkBytes = SelectChunkBytes(_ewmaBytesPerSecond);
            Volatile.Write(ref _currentChunkBytes, nextChunkBytes);
        }
    }

    private static int SelectChunkBytes(double bytesPerSecond)
    {
        if (bytesPerSecond < FiveMiBPerSecond)
        {
            return MinChunkBytes;
        }

        if (bytesPerSecond < TwentyFiveMiBPerSecond)
        {
            return DefaultChunkBytes;
        }

        if (bytesPerSecond < EightyMiBPerSecond)
        {
            return 512 * 1024;
        }

        return MaxChunkBytes;
    }
}
