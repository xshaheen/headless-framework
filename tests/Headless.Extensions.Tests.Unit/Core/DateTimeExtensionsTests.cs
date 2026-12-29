using Humanizer;

namespace Tests.Core;

public sealed class DateTimeExtensionsTests
{
    [Fact]
    public void clear_time_test()
    {
        // given
        var dateTime = new DateTime(2021, 1, 1, 12, 30, 45, 123);

        // when
        var result = dateTime.ClearTime();

        // then
        result.Should().Be(new DateTime(2021, 1, 1));
    }

    [Fact]
    public void truncate_to_milliseconds_test()
    {
        // given
        var dateTime = new DateTime(2021, 1, 1, 12, 30, 45, 123);

        // when
        var result = dateTime.TruncateToMilliseconds();

        // then
        result.Should().Be(new DateTime(2021, 1, 1, 12, 30, 45, 123));
    }

    [Fact]
    public void truncate_to_seconds_test()
    {
        // given
        var dateTime = new DateTime(2021, 1, 1, 12, 30, 45, 123);

        // when
        var result = dateTime.TruncateToSeconds();

        // then
        result.Should().Be(new DateTime(2021, 1, 1, 12, 30, 45));
    }

    [Fact]
    public void truncate_to_minutes_test()
    {
        // given
        var dateTime = new DateTime(2021, 1, 1, 12, 30, 45, 123);

        // when
        var result = dateTime.TruncateToMinutes();

        // then
        result.Should().Be(new DateTime(2021, 1, 1, 12, 30, 0));
    }

    [Fact]
    public void truncate_to_hours_test()
    {
        // given
        var dateTime = new DateTime(2021, 1, 1, 12, 30, 45, 123);

        // when
        var result = dateTime.TruncateToHours();

        // then
        result.Should().Be(new DateTime(2021, 1, 1, 12, 0, 0));
    }

    public static readonly TheoryData<DateTime, TimeSpan, DateTime> SafeAddData = new()
    {
        { DateTime.MinValue, -15.Minutes(), DateTime.MinValue },
        { DateTime.MaxValue, 15.Minutes(), DateTime.MaxValue },
        { DateTime.MaxValue.Add(-10.Minutes()), 15.Minutes(), DateTime.MaxValue },
        { DateTime.MinValue.Add(10.Minutes()), -15.Minutes(), DateTime.MinValue },
        { new DateTime(2021, 1, 1), 10.Hours(), new DateTime(2021, 1, 1, 10, 0, 0, 0) },
        { new DateTime(2021, 1, 1, 10, 0, 0, 0), -10.Hours(), new DateTime(2021, 1, 1) },
    };

    [Theory]
    [MemberData(nameof(SafeAddData))]
    public void safe_add_test(DateTime dateTime, TimeSpan timeSpan, DateTime expected)
    {
        // when
        var result = dateTime.SafeAdd(timeSpan);

        // then
        result.Should().Be(expected);
    }

    [Fact]
    public void floor_test()
    {
        // given
        var dateTime = new DateTime(2021, 1, 1, 12, 31, 45, 123);

        // when
        var result = dateTime.Floor(TimeSpan.FromMinutes(15));

        // then
        result.Should().Be(new DateTime(2021, 1, 1, 12, 30, 0));
    }

    [Fact]
    public void ceiling_test()
    {
        // given
        var dateTime = new DateTime(2021, 1, 1, 12, 31, 45, 123);

        // when
        var result = dateTime.Ceiling(TimeSpan.FromMinutes(15));

        // then
        result.Should().Be(new DateTime(2021, 1, 1, 12, 45, 0));
    }

    [Fact]
    public void should_keep_value_when_ceiling_already_on_boundary()
    {
        // given
        var dateTime = new DateTime(2021, 1, 1, 12, 0, 0);

        // when
        var result = dateTime.Ceiling(TimeSpan.FromHours(1));

        // then
        result.Should().Be(dateTime);
    }

    [Theory]
    [InlineData(DateTimeKind.Utc)]
    [InlineData(DateTimeKind.Local)]
    [InlineData(DateTimeKind.Unspecified)]
    public void should_preserve_kind_when_clear_time(DateTimeKind kind)
    {
        // given - DateTime equality ignores Kind, so Kind must be asserted explicitly
        var dateTime = new DateTime(2021, 1, 1, 12, 30, 45, kind);

        // when
        var result = dateTime.ClearTime();

        // then
        result.Kind.Should().Be(kind);
        result.Should().Be(new DateTime(2021, 1, 1));
    }

    [Theory]
    [InlineData(DateTimeKind.Utc)]
    [InlineData(DateTimeKind.Local)]
    [InlineData(DateTimeKind.Unspecified)]
    public void should_preserve_kind_when_truncate_helpers(DateTimeKind kind)
    {
        // given - sub-millisecond ticks so every truncation level actually changes the value
        var dateTime = new DateTime(2021, 1, 1, 12, 30, 45, 123, kind).AddTicks(4567);

        // when / then
        dateTime.TruncateToMilliseconds().Kind.Should().Be(kind);
        dateTime.TruncateToSeconds().Kind.Should().Be(kind);
        dateTime.TruncateToMinutes().Kind.Should().Be(kind);
        dateTime.TruncateToHours().Kind.Should().Be(kind);
    }

    [Fact]
    public void should_return_utc_input_unchanged_when_normalize_to_utc()
    {
        // given
        var utc = new DateTime(2024, 11, 27, 12, 0, 0, DateTimeKind.Utc);

        // when
        var result = utc.NormalizeToUtc();

        // then
        result.Kind.Should().Be(DateTimeKind.Utc);
        result.Should().Be(utc);
    }

    [Fact]
    public void should_convert_local_kind_to_utc_when_normalize_to_utc()
    {
        // given
        var local = new DateTime(2024, 11, 27, 12, 0, 0, DateTimeKind.Local);
        var offset = TimeZoneInfo.Local.GetUtcOffset(local);
        var expected = DateTime.SpecifyKind(local - offset, DateTimeKind.Utc);

        // when
        var result = local.NormalizeToUtc();

        // then - the clock value SHIFTS by the host offset; only the instant is preserved
        result.Kind.Should().Be(DateTimeKind.Utc);
        result.Should().Be(expected);
    }

    [Fact]
    public void should_stamp_unspecified_kind_without_shifting_the_value_when_normalize_to_utc()
    {
        // given
        var unspecified = new DateTime(2024, 11, 27, 12, 0, 0, DateTimeKind.Unspecified);

        // when
        var result = unspecified.NormalizeToUtc();

        // then - same clock value, only Kind is stamped: Unspecified is assumed to ALREADY be UTC
        result.Kind.Should().Be(DateTimeKind.Utc);
        result.Should().Be(DateTime.SpecifyKind(unspecified, DateTimeKind.Utc));
    }

    [Fact]
    public void should_floor_sub_millisecond_ticks_when_truncate_to_milliseconds()
    {
        // given - 123 ms plus 4567 sub-millisecond ticks
        var dateTime = new DateTime(2021, 1, 1, 12, 30, 45, 123).AddTicks(4567);

        // when
        var result = dateTime.TruncateToMilliseconds();

        // then
        result.Should().Be(new DateTime(2021, 1, 1, 12, 30, 45, 123));
    }

    [Fact]
    public void should_clamp_to_max_without_overflowing_for_extreme_positive_span_when_safe_add()
    {
        // given - date.Ticks + value.Ticks overflows long before the bounds check in the old code,
        // wrapping negative and wrongly returning MinValue instead of clamping to MaxValue
        var dateTime = new DateTime(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        // when
        var result = dateTime.SafeAdd(TimeSpan.MaxValue);

        // then
        result.Should().Be(DateTime.MaxValue);
    }

    [Fact]
    public void should_clamp_to_min_without_overflowing_for_time_span_min_value_when_safe_add()
    {
        // given
        var dateTime = new DateTime(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        // when
        var result = dateTime.SafeAdd(TimeSpan.MinValue);

        // then
        result.Should().Be(DateTime.MinValue);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    public void should_throw_argument_out_of_range_for_non_positive_interval_when_floor_and_ceiling(int minutes)
    {
        // given
        var dateTime = new DateTime(2021, 1, 1, 12, 31, 0, DateTimeKind.Utc);
        var interval = TimeSpan.FromMinutes(minutes);

        // when / then
        FluentActions.Invoking(() => dateTime.Floor(interval)).Should().Throw<ArgumentOutOfRangeException>();
        FluentActions.Invoking(() => dateTime.Ceiling(interval)).Should().Throw<ArgumentOutOfRangeException>();
    }

    [Fact]
    public void should_treat_unspecified_as_utc_without_local_offset_shift_in_utc_and_unix_helpers()
    {
        // given - Unspecified values represent UTC instants (matching NormalizeToUtc)
        var unspecified = new DateTime(2026, 6, 15, 0, 30, 0, DateTimeKind.Unspecified);
        var expectedUtc = new DateTime(2026, 6, 15, 0, 30, 0, DateTimeKind.Utc);
        var expectedOffset = new DateTimeOffset(expectedUtc);

        // when / then
        unspecified.ToUtcDateOnly().Should().Be(new DateOnly(2026, 6, 15));
        unspecified.ToUtcTimeOnly().Should().Be(new TimeOnly(0, 30, 0));
        unspecified.ToUnixTimeSeconds().Should().Be(expectedOffset.ToUnixTimeSeconds());
        unspecified.ToUnixTimeMilliseconds().Should().Be(expectedOffset.ToUnixTimeMilliseconds());
    }

    [Fact]
    public void should_throw_argument_exception_on_dst_spring_forward_gap_when_as_timezone()
    {
        // given - 2026-03-08 02:30 does not exist in America/New_York (clocks jump 02:00 -> 03:00)
        var newYork = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");
        var gapTime = new DateTime(2026, 3, 8, 2, 30, 0, DateTimeKind.Unspecified);
        newYork.IsInvalidTime(gapTime).Should().BeTrue();

        // when / then
        FluentActions.Invoking(() => gapTime.AsTimezone(newYork)).Should().Throw<ArgumentException>();

        // valid times before and after the gap still resolve cleanly
        var beforeGap = new DateTime(2026, 3, 8, 1, 30, 0, DateTimeKind.Unspecified).AsTimezone(newYork);
        beforeGap.Offset.Should().Be(TimeSpan.FromHours(-5));

        var afterGap = new DateTime(2026, 3, 8, 3, 30, 0, DateTimeKind.Unspecified).AsTimezone(newYork);
        afterGap.Offset.Should().Be(TimeSpan.FromHours(-4));
    }
}
