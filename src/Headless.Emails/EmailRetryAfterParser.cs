// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Net.Http.Headers;

namespace Headless.Emails;

/// <summary>
/// Parses HTTP <c>Retry-After</c> and millisecond/second rate-limit headers into a non-negative <see cref="TimeSpan"/>.
/// </summary>
internal static class EmailRetryAfterParser
{
    private const long _MaxSeconds = long.MaxValue / TimeSpan.TicksPerSecond;
    private const long _MaxMilliseconds = long.MaxValue / TimeSpan.TicksPerMillisecond;

    public static TimeSpan? Parse(RetryConditionHeaderValue? header, TimeProvider? timeProvider = null)
    {
        if (header is null)
        {
            return null;
        }

        if (header.Delta is { } delta)
        {
            return delta < TimeSpan.Zero ? TimeSpan.Zero : delta;
        }

        if (header.Date is { } date)
        {
            var remaining = date - (timeProvider ?? TimeProvider.System).GetUtcNow();

            return remaining < TimeSpan.Zero ? TimeSpan.Zero : remaining;
        }

        return null;
    }

    public static TimeSpan? ParseHeaderValue(string? value, TimeProvider? timeProvider = null)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var trimmed = value.Trim();

        if (long.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out var seconds))
        {
            return seconds is >= 0 and <= _MaxSeconds ? TimeSpan.FromSeconds(seconds) : null;
        }

        if (
            DateTimeOffset.TryParse(
                trimmed,
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                out var date
            )
        )
        {
            var remaining = date - (timeProvider ?? TimeProvider.System).GetUtcNow();

            return remaining < TimeSpan.Zero ? TimeSpan.Zero : remaining;
        }

        return null;
    }

    public static TimeSpan? ParseSeconds(string? value)
    {
        if (
            !string.IsNullOrWhiteSpace(value)
            && long.TryParse(value.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var seconds)
            && seconds is >= 0 and <= _MaxSeconds
        )
        {
            return TimeSpan.FromSeconds(seconds);
        }

        return null;
    }

    public static TimeSpan? ParseMilliseconds(string? value)
    {
        if (
            !string.IsNullOrWhiteSpace(value)
            && long.TryParse(value.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var milliseconds)
            && milliseconds is >= 0 and <= _MaxMilliseconds
        )
        {
            return TimeSpan.FromMilliseconds(milliseconds);
        }

        return null;
    }
}
