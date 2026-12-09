// Copyright (c) Mahmoud Shaheen. All rights reserved.

using FluentValidation;
using Microsoft.Extensions.Time.Testing;

namespace Tests;

public sealed class DateTimeValidatorsDateOnlyTests
{
    // Current UTC date resolves to 2026-06-27.
    private static readonly DateTimeOffset _Now = new(2026, 6, 27, 12, 0, 0, TimeSpan.Zero);
    private static readonly DateOnly _Today = new(2026, 6, 27);
    private static readonly DateOnly _Past = new(2020, 1, 1);
    private static readonly DateOnly _Future = new(2030, 1, 1);

    private static FakeTimeProvider _Clock() => new(_Now);

    [Theory]
    [InlineData("InThePast", "past", true, null)]
    [InlineData("InThePast", "today", false, "g:must_be_in_past")]
    [InlineData("InThePast", "future", false, "g:must_be_in_past")]
    [InlineData("NotInThePast", "past", false, "g:must_not_be_in_past")]
    [InlineData("NotInThePast", "today", true, null)]
    [InlineData("NotInThePast", "future", true, null)]
    [InlineData("InTheFuture", "past", false, "g:must_be_in_future")]
    [InlineData("InTheFuture", "today", false, "g:must_be_in_future")]
    [InlineData("InTheFuture", "future", true, null)]
    [InlineData("NotInTheFuture", "past", true, null)]
    [InlineData("NotInTheFuture", "today", true, null)]
    [InlineData("NotInTheFuture", "future", false, "g:must_not_be_in_future")]
    public void should_validate_relative_date_only_rules(string rule, string when, bool isValid, string? errorCode)
    {
        var validator = rule switch
        {
            "InThePast" => ValidatorAssert.Rule<DateOnly>(r => r.InThePast(_Clock())),
            "NotInThePast" => ValidatorAssert.Rule<DateOnly>(r => r.NotInThePast(_Clock())),
            "InTheFuture" => ValidatorAssert.Rule<DateOnly>(r => r.InTheFuture(_Clock())),
            "NotInTheFuture" => ValidatorAssert.Rule<DateOnly>(r => r.NotInTheFuture(_Clock())),
            _ => throw new ArgumentOutOfRangeException(nameof(rule)),
        };

        var value = when switch
        {
            "past" => _Past,
            "today" => _Today,
            "future" => _Future,
            _ => throw new ArgumentOutOfRangeException(nameof(when)),
        };

        validator.AssertValid(value, isValid, errorCode);
    }

    [Theory]
    [InlineData(2000, 6, 27, 18, true)]
    [InlineData(2008, 6, 27, 18, true)] // Born exactly 18 years ago today.
    [InlineData(2008, 6, 28, 18, false)] // 18th birthday is tomorrow (age 17).
    [InlineData(2030, 1, 1, 1, false)] // Future birth date.
    public void should_validate_minimum_age(int year, int month, int day, int minimumAge, bool isValid)
    {
        var validator = ValidatorAssert.Rule<DateOnly>(r => r.MinimumAge(minimumAge, _Clock()));

        validator.AssertValid(new DateOnly(year, month, day), isValid, "g:minimum_age");
    }

    [Fact]
    public void minimum_age_throws_for_negative_argument()
    {
        Action act = () => ValidatorAssert.Rule<DateOnly>(r => r.MinimumAge(-1, _Clock()));

        act.Should().Throw<ArgumentOutOfRangeException>();
    }

    [Fact]
    public void nullable_rules_pass_null_and_validate_present_value()
    {
        var allNullable = ValidatorAssert.Rule<DateOnly?>(r =>
            r.InThePast(_Clock()).NotInTheFuture(_Clock()).MinimumAge(18, _Clock())
        );
        allNullable.AssertValid(null, isValid: true);

        var minAge = ValidatorAssert.Rule<DateOnly?>(r => r.MinimumAge(18, _Clock()));
        minAge.AssertValid(new DateOnly(2020, 1, 1), isValid: false, "g:minimum_age");
    }
}
