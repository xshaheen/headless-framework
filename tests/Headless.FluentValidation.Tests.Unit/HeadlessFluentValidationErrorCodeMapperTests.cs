// Copyright (c) Mahmoud Shaheen. All rights reserved.

using FluentValidation;

namespace Tests;

public sealed class FluentValidationErrorCodeMapperTests
{
    [Theory]
    [InlineData("EmailValidator", "g:invalid_email")]
    [InlineData("CreditCardValidator", "g:invalid_credit_card")]
    [InlineData("GreaterThanOrEqualValidator", "g:greater_than_or_equal")]
    [InlineData("GreaterThanValidator", "g:greater_than")]
    [InlineData("LessThanOrEqualValidator", "g:less_than_or_equal")]
    [InlineData("LessThanValidator", "g:less_than")]
    [InlineData("MinimumLengthValidator", "g:minimum_length")]
    [InlineData("MaximumLengthValidator", "g:maximum_length")]
    [InlineData("LengthValidator", "g:invalid_length")]
    [InlineData("ExactLengthValidator", "g:exact_length")]
    [InlineData("InclusiveBetweenValidator", "g:inclusive_between")]
    [InlineData("ExclusiveBetweenValidator", "g:exclusive_between")]
    [InlineData("ScalePrecisionValidator", "g:invalid_scale_precision")]
    [InlineData("EmptyValidator", "g:must_be_empty")]
    [InlineData("NotEmptyValidator", "g:must_be_not_empty")]
    [InlineData("NullValidator", "g:must_be_null")]
    [InlineData("NotNullValidator", "g:must_be_not_null")]
    [InlineData("EqualValidator", "g:must_equal")]
    [InlineData("NotEqualValidator", "g:must_not_equal")]
    [InlineData("EnumValidator", "g:enum_out_of_range")]
    [InlineData("StringEnumValidator", "g:enum_out_of_range")]
    [InlineData("RegularExpressionValidator", "g:invalid_pattern")]
    [InlineData("PredicateValidator", "g:invalid_condition")]
    [InlineData("AsyncPredicateValidator", "g:invalid_condition")]
    [InlineData(null, null)]
    [InlineData("CustomValidator", "CustomValidator")]
    [InlineData("MyCustomValidator", "MyCustomValidator")]
    [InlineData("UnknownValidator", "UnknownValidator")]
    [InlineData("custom:my_error", "custom:my_error")]
    [InlineData("", "")]
    // Case-sensitive: wrong case returns original.
    [InlineData("emailvalidator", "emailvalidator")]
    [InlineData("EMAILVALIDATOR", "EMAILVALIDATOR")]
    [InlineData("emailValidator", "emailValidator")]
    public void should_map_error_code(string? fluentCode, string? expectedCode)
    {
        HeadlessFluentValidationErrorCodeMapper.MapToHeadlessErrorCode(fluentCode).Should().Be(expectedCode);
    }

    [Fact]
    public void should_map_is_enum_name_failure_to_enum_out_of_range()
    {
        var validator = ValidatorAssert.Rule<string>(r => r.IsEnumName(typeof(DayOfWeek)));

        var errors = validator.Validate(new Box<string>("NotADay")).Errors.ToValidationErrors();

        errors["value"].Should().ContainSingle().Which.Code.Should().Be("g:enum_out_of_range");
    }
}
