// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Messaging.Persistence;
using Headless.Testing.Tests;

namespace Tests.Persistence;

public sealed class MessageChangeCursorTests : TestBase
{
    [Fact]
    public void should_normalize_non_utc_start_marker_to_utc()
    {
        var nonUtc = new DateTimeOffset(2026, 6, 15, 14, 30, 0, TimeSpan.FromHours(3));

        var cursor = MessageChangeCursor.StartAt(nonUtc);

        cursor.PassAfter.Should().Be(nonUtc.ToUniversalTime());
        cursor.PassAfter.Offset.Should().Be(TimeSpan.Zero);
        cursor.PassThrough.Should().Be(nonUtc.ToUniversalTime());
        cursor.PassThrough.Offset.Should().Be(TimeSpan.Zero);
    }

    [Fact]
    public void should_normalize_non_utc_pass_through_to_utc_on_next_pass()
    {
        var nonUtc = new DateTimeOffset(2026, 6, 15, 14, 30, 0, TimeSpan.FromHours(3));
        var cursor = new MessageChangeCursor { PassAfter = nonUtc, PassThrough = nonUtc };

        var nextWithNull = cursor.NextPass(latestChangedAt: null, TimeSpan.FromSeconds(5));
        var nextWithEarlier = cursor.NextPass(nonUtc.AddSeconds(-10), TimeSpan.FromSeconds(5));

        nextWithNull.PassAfter.Offset.Should().Be(TimeSpan.Zero);
        nextWithNull.PassThrough.Offset.Should().Be(TimeSpan.Zero);
        nextWithNull.PassThrough.Should().Be(nonUtc.ToUniversalTime());
        nextWithEarlier.PassAfter.Offset.Should().Be(TimeSpan.Zero);
        nextWithEarlier.PassThrough.Offset.Should().Be(TimeSpan.Zero);
        nextWithEarlier.PassThrough.Should().Be(nonUtc.ToUniversalTime());
    }

    [Fact]
    public void should_not_underflow_when_negative_offset_pass_through_is_near_min_value()
    {
        // Local time is 0001-01-01 00:00:05 -05:00 (05:00:05 UTC): subtracting 10s in local time underflows DateTime.MinValue,
        // while subtracting in UTC yields 0001-01-01 04:59:55Z.
        var nearMinWithNegativeOffset = new DateTimeOffset(1, 1, 1, 0, 0, 5, TimeSpan.FromHours(-5));
        var cursor = new MessageChangeCursor
        {
            PassAfter = nearMinWithNegativeOffset,
            PassThrough = nearMinWithNegativeOffset,
        };

        var next = cursor.NextPass(latestChangedAt: null, TimeSpan.FromSeconds(10));

        next.PassAfter.Should().Be(new DateTimeOffset(1, 1, 1, 4, 59, 55, TimeSpan.Zero));
        next.PassAfter.Offset.Should().Be(TimeSpan.Zero);
        next.PassThrough.Should().Be(new DateTimeOffset(1, 1, 1, 5, 0, 5, TimeSpan.Zero));
        next.PassThrough.Offset.Should().Be(TimeSpan.Zero);
    }
}
