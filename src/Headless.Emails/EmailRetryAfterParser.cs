// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Net.Http.Headers;

namespace Headless.Emails;

/// <summary>
/// Parses HTTP <c>Retry-After</c> and millisecond/second rate-limit headers into a non-negative <see cref="TimeSpan"/>.
/// </summary>
internal static class EmailRetryAfterParser
{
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

        if (
            long.TryParse(value.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var seconds)
            && seconds >= 0
        )
        {
            return TimeSpan.FromSeconds(seconds);
        }

        if (
            DateTimeOffset.TryParse(
                value.Trim(),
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
            && seconds >= 0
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
            && milliseconds >= 0
        )
        {
            return TimeSpan.FromMilliseconds(milliseconds);
        }

        return null;
    }
}
