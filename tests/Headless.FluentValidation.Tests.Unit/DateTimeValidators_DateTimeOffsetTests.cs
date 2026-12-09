// Copyright (c) Mahmoud Shaheen. All rights reserved.

using FluentValidation;
using Microsoft.Extensions.Time.Testing;

namespace Tests;

public sealed class DateTimeValidatorsDateTimeOffsetTests
{
    private static readonly DateTimeOffset _Now = new(2026, 6, 27, 12, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset _Past = new(2020, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset _Future = new(2030, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private static FakeTimeProvider _Clock() => new(_Now);

    [Theory]
    [InlineData("InThePast", "past", true, null)]
    [InlineData("InThePast", "now", false, "g:must_be_in_past")]
    [InlineData("InThePast", "future", false, "g:must_be_in_past")]
    [InlineData("InTheFuture", "past", false, "g:must_be_in_future")]
    [InlineData("InTheFuture", "now", false, "g:must_be_in_future")]
    [InlineData("InTheFuture", "future", true, null)]
    [InlineData("NotInThePast", "past", false, "g:must_not_be_in_past")]
    [InlineData("NotInThePast", "now", true, null)]
    [InlineData("NotInThePast", "future", true, null)]
    [InlineData("NotInTheFuture", "past", true, null)]
    [InlineData("NotInTheFuture", "now", true, null)]
    [InlineData("NotInTheFuture", "future", false, "g:must_not_be_in_future")]
    public void should_validate_relative_date_time_offset_rules(
        string rule,
        string when,
        bool isValid,
        string? errorCode
    )
    {
        var validator = rule switch
        {
            "InThePast" => ValidatorAssert.Rule<DateTimeOffset>(r => r.InThePast(_Clock())),
            "InTheFuture" => ValidatorAssert.Rule<DateTimeOffset>(r => r.InTheFuture(_Clock())),
            "NotInThePast" => ValidatorAssert.Rule<DateTimeOffset>(r => r.NotInThePast(_Clock())),
            "NotInTheFuture" => ValidatorAssert.Rule<DateTimeOffset>(r => r.NotInTheFuture(_Clock())),
            _ => throw new ArgumentOutOfRangeException(nameof(rule)),
        };

        var value = when switch
        {
            "past" => _Past,
            "now" => _Now,
            "future" => _Future,
            _ => throw new ArgumentOutOfRangeException(nameof(when)),
        };

        validator.AssertValid(value, isValid, errorCode);
    }

    [Fact]
    public void nullable_rules_pass_null_and_validate_present_value()
    {
        var allNullable = ValidatorAssert.Rule<DateTimeOffset?>(r =>
            r.InThePast(_Clock()).InTheFuture(_Clock()).NotInThePast(_Clock()).NotInTheFuture(_Clock())
        );
        allNullable.AssertValid(null, isValid: true);

        var inThePast = ValidatorAssert.Rule<DateTimeOffset?>(r => r.InThePast(_Clock()));
        inThePast.AssertValid(_Future, isValid: false, "g:must_be_in_past");
    }
}
