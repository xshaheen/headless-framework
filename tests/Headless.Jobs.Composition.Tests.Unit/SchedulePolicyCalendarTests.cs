// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Jobs;
using Headless.Testing.Tests;

namespace Tests;

/// <summary>
/// Admission across DST transitions and across composed policies. Expected instants are derived by hand from each zone's
/// 2026 offsets, never from the code under test. A policy names its zone by id, so these run on the host's tzdata.
/// </summary>
public sealed class SchedulePolicyCalendarTests : TestBase
{
    private const string _Cairo = "Africa/Cairo";
    private const string _NewYork = "America/New_York";
    private const string _Berlin = "Europe/Berlin";

    [Theory]
    // The whole 00:00-01:00 window of 24 April is skipped, so the next one is 25 April.
    [InlineData(_Cairo, "00:00", "01:00", "2026-04-23T21:30:00Z", "2026-04-24T21:00:00Z")]
    // 02:00-03:00 is skipped on 8 March, so the next one is 9 March.
    [InlineData(_NewYork, "02:00", "03:00", "2026-03-08T00:00:00Z", "2026-03-09T06:00:00Z")]
    // The window opens inside the gap, so it is open as soon as the clock lands on 03:00.
    [InlineData(_Berlin, "02:30", "04:00", "2026-03-29T00:00:00Z", "2026-03-29T01:00:00Z")]
    public void should_open_a_window_after_a_spring_forward_gap(
        string zone,
        string start,
        string end,
        string from,
        string expected
    )
    {
        var calendar = _Compile(_Window("gap", zone, start, end));

        calendar.NextAdmitted(_At(from)).Should().Be(_At(expected));
    }

    [Theory]
    [InlineData(_Cairo, "23:00", "00:00", "2026-10-29T20:00:00Z", "2026-10-29T21:00:00Z", "2026-10-29T22:00:00Z")]
    [InlineData(_NewYork, "01:00", "02:00", "2026-11-01T05:00:00Z", "2026-11-01T06:00:00Z", "2026-11-01T07:00:00Z")]
    [InlineData(_Berlin, "02:00", "03:00", "2026-10-25T00:00:00Z", "2026-10-25T01:00:00Z", "2026-10-25T02:00:00Z")]
    public void should_admit_both_passes_of_a_repeated_window(
        string zone,
        string start,
        string end,
        string firstPass,
        string secondPass,
        string closed
    )
    {
        var calendar = _Compile(_Window("overlap", zone, start, end));

        calendar.IsAdmitted(_At(firstPass)).Should().BeTrue();
        calendar.IsAdmitted(_At(secondPass)).Should().BeTrue();
        calendar.IsAdmitted(_At(closed)).Should().BeFalse();
    }

    [Fact]
    public void should_end_an_excluded_date_at_the_local_midnight_of_the_day_the_clock_falls_back()
    {
        var calendar = _Compile(
            new SchedulePolicyBuilder("holiday").InTimeZone(_Cairo).ExcludeDate(new DateOnly(2026, 10, 29)).Build()
        );

        calendar.NextAdmitted(_At("2026-10-29T00:00:00Z")).Should().Be(_At("2026-10-29T22:00:00Z"));
        calendar.ExclusionReason(_At("2026-10-29T12:00:00Z")).Should().Contain("2026-10-29").And.Contain("holiday");
    }

    [Fact]
    public void should_judge_the_weekday_in_the_policy_zone()
    {
        var calendar = _Compile(
            new SchedulePolicyBuilder("mondays").InTimeZone(_Cairo).AllowWeekdays(DayOfWeek.Monday).Build()
        );

        // 4 January 2026 is a Sunday, and 22:00Z is already Monday in Cairo.
        calendar.IsAdmitted(_At("2026-01-04T21:59:00Z")).Should().BeFalse();
        calendar.IsAdmitted(_At("2026-01-04T22:00:00Z")).Should().BeTrue();
    }

    [Fact]
    public void should_admit_only_what_every_required_policy_admits_and_no_excluded_one_does()
    {
        var calendar = _Compile(
            new SchedulePolicyBuilder("office").Require("morning").ExceptWhen("standup").Build(),
            _Window("morning", "UTC", "08:00", "12:00"),
            _Window("standup", "UTC", "08:00", "09:00")
        );

        calendar.NextAdmitted(_At("2026-01-05T07:00:00Z")).Should().Be(_At("2026-01-05T09:00:00Z"));
        calendar.NextAdmitted(_At("2026-01-05T12:00:00Z")).Should().Be(_At("2026-01-06T09:00:00Z"));
        calendar.ExclusionReason(_At("2026-01-05T08:30:00Z")).Should().Contain("standup");
    }

    [Fact]
    public void should_report_a_calendar_that_never_opens()
    {
        var calendar = _Compile(
            new SchedulePolicyBuilder("never").AllowWeekdays(DayOfWeek.Monday).ExceptWhen("mondays").Build(),
            new SchedulePolicyBuilder("mondays").AllowWeekdays(DayOfWeek.Monday).Build()
        );

        calendar.NextAdmitted(_At("2026-01-05T00:00:00Z")).Should().BeNull();
    }

    [Fact]
    public void should_refuse_a_reference_cycle_and_a_missing_reference()
    {
        var cycle = () =>
            _Compile(
                new SchedulePolicyBuilder("first").Require("second").Build(),
                new SchedulePolicyBuilder("second").ExceptWhen("first").Build()
            );
        var missing = () => _Compile(new SchedulePolicyBuilder("first").Require("nowhere").Build());

        cycle.Should().Throw<ArgumentException>();
        missing.Should().Throw<JobSchedulePolicyNotFoundException>();
    }

    [Fact]
    public void should_keep_a_wrapped_window_open_past_midnight()
    {
        var calendar = _Compile(_Window("night", "UTC", "22:00", "06:00"));

        calendar.IsAdmitted(_At("2026-01-06T01:00:00Z")).Should().BeTrue();
        calendar.IsAdmitted(_At("2026-01-06T06:00:00Z")).Should().BeFalse();
        calendar.NextAdmitted(_At("2026-01-06T06:00:00Z")).Should().Be(_At("2026-01-06T22:00:00Z"));
    }

    [Fact]
    public void should_refuse_a_policy_that_cannot_mean_anything()
    {
        SchedulePolicy[] invalid =
        [
            new SchedulePolicyBuilder("zone").InTimeZone("Nowhere/City").Build(),
            _Window("empty", "UTC", "09:00", "09:00"),
            new SchedulePolicyBuilder("month").ExcludeAnnualDate(13, 1).Build(),
        ];

        foreach (var policy in invalid)
        {
            var normalize = () => SchedulePolicyValidator.Normalize(policy);

            normalize.Should().Throw<ArgumentException>(policy.Name);
        }
    }

    private static ScheduleCalendar _Compile(params SchedulePolicy[] policies)
    {
        return ScheduleCalendar.Compile(
            policies[0].Name,
            policies.ToDictionary(static x => x.Name, StringComparer.Ordinal)
        );
    }

    private static SchedulePolicy _Window(string name, string zone, string start, string end)
    {
        return new SchedulePolicyBuilder(name)
            .InTimeZone(zone)
            .AllowBetween(
                TimeOnly.ParseExact(start, "HH:mm", CultureInfo.InvariantCulture),
                TimeOnly.ParseExact(end, "HH:mm", CultureInfo.InvariantCulture)
            )
            .Build();
    }

    private static DateTimeOffset _At(string instant)
    {
        return DateTimeOffset.Parse(instant, CultureInfo.InvariantCulture);
    }
}
