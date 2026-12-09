// Copyright (c) Mahmoud Shaheen. All rights reserved.

using FluentValidation;

namespace Tests;

public sealed class EgyptianNationalIdValidatorsTests
{
    private static readonly InlineValidator<Box<string?>> _Validator = ValidatorAssert.Rule<string?>(r =>
        r.EgyptianNationalId()
    );

    [Theory]
    [InlineData(null, true)]
    [InlineData("29809291702345", true)]
    [InlineData("1234567890", false)]
    public void should_validate_egyptian_national_id(string? nationalId, bool isValid)
    {
        _Validator.AssertValid(nationalId, isValid);
    }
}
