// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Coordination;
using Headless.Testing.Tests;

namespace Tests;

public sealed class MembershipDutyAgesFormatTests : TestBase
{
    [Fact]
    public void should_round_trip_duty_ages_at_millisecond_precision()
    {
        // given
        var ages = new Dictionary<string, TimeSpan>(StringComparer.Ordinal)
        {
            ["jobs.stall-reclaim"] = TimeSpan.FromMilliseconds(1500.7),
            ["messaging.collector"] = TimeSpan.Zero,
        };

        // when
        var parsed = MembershipDutyAgesFormat.Parse(MembershipDutyAgesFormat.Serialize(ages));

        // then
        parsed
            .Should()
            .Equal(
                new Dictionary<string, TimeSpan>(StringComparer.Ordinal)
                {
                    ["jobs.stall-reclaim"] = TimeSpan.FromMilliseconds(1500),
                    ["messaging.collector"] = TimeSpan.Zero,
                }
            );
    }

    [Fact]
    public void should_store_nothing_for_an_empty_map()
    {
        MembershipDutyAgesFormat.Serialize(new Dictionary<string, TimeSpan>(StringComparer.Ordinal)).Should().BeNull();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("[1, 2]")]
    [InlineData("{\"jobs.stall-reclaim\": ")]
    public void should_read_a_missing_or_malformed_value_as_empty(string? stored)
    {
        MembershipDutyAgesFormat.Parse(stored).Should().BeEmpty();
    }

    [Fact]
    public void should_skip_entries_that_are_not_a_non_negative_whole_number()
    {
        // when
        var parsed = MembershipDutyAgesFormat.Parse(
            """{"good": 40, "negative": -5, "text": "40", "fraction": 1.5, "nested": {}}"""
        );

        // then
        parsed
            .Should()
            .Equal(
                new Dictionary<string, TimeSpan>(StringComparer.Ordinal) { ["good"] = TimeSpan.FromMilliseconds(40) }
            );
    }
}
