using MangaIngestWithUpscaling.Api.Upscaling;

namespace MangaIngestWithUpscaling.Tests.Api.Upscaling;

/// <summary>
///     The worker timestamp sanitization behind the page-stream metadata mapping
///     (<c>UpscalingDistributionService.SanitizeUpscaledAtUtc</c>): an absent or out-of-range
///     unix-ms report degrades to "now" instead of throwing, and every accepted value maps to its
///     exact UTC instant. The worker is a peer, not a trusted source, so the mapping must never
///     fail an upload on a bad timestamp.
/// </summary>
public class UpscalingDistributionServiceTimestampSanitizationTests
{
    [Theory]
    [InlineData(0, 1970, 1, 1, 0, 0, 0)]
    [InlineData(946684800000, 2000, 1, 1, 0, 0, 0)]
    [InlineData(1767225600000, 2026, 1, 1, 0, 0, 0)] // 2026-01-01T00:00:00Z
    public void Sanitize_MapsAcceptedUnixMillisecondsToTheExactUtcInstant(
        long unixMs,
        int year,
        int month,
        int day,
        int hour,
        int minute,
        int second
    )
    {
        DateTime result = UpscalingDistributionService.SanitizeUpscaledAtUtc(true, unixMs);

        Assert.Equal(
            new DateTime(year, month, day, hour, minute, second, DateTimeKind.Utc),
            result
        );
    }

    [Theory]
    // Both ends of the long range: far outside any DateTimeOffset instant.
    [InlineData(long.MinValue)]
    [InlineData(long.MaxValue)]
    // One millisecond below the earliest representable instant (0001-01-01T00:00:00Z).
    [InlineData(-62135596800001)]
    public void Sanitize_OutOfRangeUnixMilliseconds_FallsBackToNowWithoutThrowing(long unixMs)
    {
        DateTime before = DateTime.UtcNow;
        DateTime result = UpscalingDistributionService.SanitizeUpscaledAtUtc(true, unixMs);
        DateTime after = DateTime.UtcNow;

        // The fallback is "now": no exception escaped, and the value sits in the call window.
        Assert.InRange(result, before, after);
    }

    [Fact]
    public void Sanitize_MissingTimestamp_FallsBackToNow()
    {
        DateTime before = DateTime.UtcNow;
        // An absent report (HasUpscaledAtUnixMs false) takes the fallback regardless of the
        // carried value.
        DateTime result = UpscalingDistributionService.SanitizeUpscaledAtUtc(false, 12345);
        DateTime after = DateTime.UtcNow;

        Assert.InRange(result, before, after);
    }
}
