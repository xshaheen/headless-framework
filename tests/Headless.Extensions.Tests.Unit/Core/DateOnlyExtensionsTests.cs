// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless;

namespace Tests.Core;

public sealed class DateOnlyExtensionsTests
{
    [Fact]
    public void should_advance_past_midnight_spring_forward_gap_when_as_timezone()
    {
        // given - Africa/Cairo springs forward from 00:00 to 01:00 on the last Friday of April (2026-04-24)
        var cairo = TimezoneConstants.EgyptTimeZone;
        var springForwardDate = new DateOnly(2026, 4, 24);
        var midnight = new DateTime(2026, 4, 24, 0, 0, 0, DateTimeKind.Unspecified);
        cairo.IsInvalidTime(midnight).Should().BeTrue();

        // when
        var result = springForwardDate.AsTimezone(cairo);

        // then - lands on the first valid instant of that day and round-trips cleanly
        result.Date.Should().Be(new DateTime(2026, 4, 24));
        result.Hour.Should().Be(1);
        result.Minute.Should().Be(0);
        result.Offset.Should().Be(cairo.GetUtcOffset(result));
        result.ToTimezone(cairo).Should().Be(result);
    }

    [Fact]
    public void should_use_midnight_for_standard_dates_when_as_timezone()
    {
        // given
        var cairo = TimezoneConstants.EgyptTimeZone;
        var date = new DateOnly(2026, 1, 15);

        // when
        var result = date.AsTimezone(cairo);

        // then
        result.Should().Be(new DateTimeOffset(2026, 1, 15, 0, 0, 0, TimeSpan.FromHours(2)));
        result.Offset.Should().Be(cairo.GetUtcOffset(result));
    }

    [Fact]
    public void should_pick_earlier_offset_for_ambiguous_midnight_when_as_timezone()
    {
        // given - a custom zone where clocks fall back from 01:00 to 00:00, repeating midnight
        var transitionStart = TimeZoneInfo.TransitionTime.CreateFixedDateRule(new DateTime(1, 1, 1, 0, 0, 0), 4, 1);
        var transitionEnd = TimeZoneInfo.TransitionTime.CreateFixedDateRule(new DateTime(1, 1, 1, 1, 0, 0), 10, 1);
        var rule = TimeZoneInfo.AdjustmentRule.CreateAdjustmentRule(
            new DateTime(2020, 1, 1),
            new DateTime(2030, 12, 31),
            TimeSpan.FromHours(1),
            transitionStart,
            transitionEnd
        );
        var zone = TimeZoneInfo.CreateCustomTimeZone(
            "Test/AmbiguousMidnight",
            TimeSpan.FromHours(2),
            "Test",
            "Standard",
            "Daylight",
            [rule]
        );
        var fallBackDate = new DateOnly(2026, 10, 1);
        zone.IsAmbiguousTime(new DateTime(2026, 10, 1, 0, 0, 0, DateTimeKind.Unspecified)).Should().BeTrue();

        // when
        var result = fallBackDate.AsTimezone(zone);

        // then - selects the earlier occurrence (+03:00) so the day starts at its first instant
        result.Should().Be(new DateTimeOffset(2026, 10, 1, 0, 0, 0, TimeSpan.FromHours(3)));
    }
}
