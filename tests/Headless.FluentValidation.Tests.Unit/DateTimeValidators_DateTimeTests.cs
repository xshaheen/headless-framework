// Copyright (c) Mahmoud Shaheen. All rights reserved.

using FluentValidation;
using Microsoft.Extensions.Time.Testing;

namespace Tests;

public sealed class DateTimeValidatorsDateTimeTests
{
    private static readonly DateTimeOffset _Now = new(2026, 6, 27, 12, 0, 0, TimeSpan.Zero);

    private static FakeTimeProvider _Clock() => new(_Now);

    [Theory]
    [InlineData(2020, 1, 1, 0, DateTimeKind.Utc, true)]
    [InlineData(2020, 1, 1, 0, DateTimeKind.Unspecified, true)]
    // A 2020 value stays in the past once converted to UTC regardless of the machine's offset (|offset| <= 14h).
    [InlineData(2020, 1, 1, 0, DateTimeKind.Local, true)]
    [InlineData(2026, 6, 27, 12, DateTimeKind.Utc, false)] // Equal to now: InThePast is strict.
    [InlineData(2030, 1, 1, 0, DateTimeKind.Utc, false)]
    public void should_validate_in_the_past(int year, int month, int day, int hour, DateTimeKind kind, bool isValid)
    {
        var validator = ValidatorAssert.Rule<DateTime>(r => r.InThePast(_Clock()));

        validator.AssertValid(new DateTime(year, month, day, hour, 0, 0, kind), isValid, "g:must_be_in_past");
    }

    [Fact]
    public void should_validate_not_in_the_past_and_future_rules()
    {
        var utcFuture = new DateTime(2030, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        ValidatorAssert.Rule<DateTime>(r => r.NotInThePast(_Clock())).AssertValid(_Now.UtcDateTime, isValid: true);
        ValidatorAssert.Rule<DateTime>(r => r.InTheFuture(_Clock())).AssertValid(utcFuture, isValid: true);
        ValidatorAssert
            .Rule<DateTime>(r => r.NotInTheFuture(_Clock()))
            .AssertValid(utcFuture, isValid: false, "g:must_not_be_in_future");
    }

    [Fact]
    public void nullable_rules_pass_when_value_is_null()
    {
        var validator = ValidatorAssert.Rule<DateTime?>(r => r.InThePast(_Clock()).NotInTheFuture(_Clock()));

        validator.AssertValid(null, isValid: true);
    }
}
