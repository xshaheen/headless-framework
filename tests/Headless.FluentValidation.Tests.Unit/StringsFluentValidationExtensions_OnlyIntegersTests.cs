// Copyright (c) Mahmoud Shaheen. All rights reserved.

using FluentValidation;

namespace Tests;

public sealed class StringsFluentValidationExtensionsOnlyIntegersTests
{
    private static readonly InlineValidator<Box<string?>> _Validator = ValidatorAssert.Rule<string?>(r =>
        r.OnlyIntegers()
    );

    [Theory]
    [InlineData(null, true)]
    [InlineData("0", true)]
    [InlineData("1", true)]
    [InlineData("9", true)]
    [InlineData("123", true)]
    [InlineData("999999", true)]
    [InlineData("-1", true)]
    [InlineData("-123", true)]
    [InlineData("-999999", true)]
    [InlineData("", false)]
    [InlineData(" ", false)]
    [InlineData("abc", false)]
    [InlineData("1a", false)]
    [InlineData("a1", false)]
    [InlineData("1.5", false)]
    [InlineData("1,5", false)]
    [InlineData("1.0", false)]
    [InlineData(" 1", false)]
    [InlineData("1 ", false)]
    [InlineData(" 1 ", false)]
    [InlineData("1 2", false)]
    [InlineData("+1", false)]
    [InlineData("1+", false)]
    [InlineData("--1", false)]
    [InlineData("1-", false)]
    public void should_validate_only_integers(string? value, bool isValid)
    {
        _Validator.AssertValid(value, isValid, "g:only_numbers");
    }

    [Fact]
    public void should_not_attach_a_root_condition_to_chained_string_validators()
    {
        Action<IRuleBuilderOptions<Box<string?>, string?>>[] rules =
        [
            r => r.OnlyIntegers(),
            r => r.OnlyDecimals(),
            r => r.Slug(),
            r => r.Username(),
            r => r.ZipCode(),
        ];

        foreach (var applyRule in rules)
        {
            var validator = new InlineValidator<Box<string?>>();
            applyRule(validator.RuleFor(x => x.Value).NotNull());

            var rule = ((IEnumerable<IValidationRule>)validator).Single();
            rule.HasCondition.Should().BeFalse();
            rule.Components.Should().AllSatisfy(component => component.HasCondition.Should().BeFalse());
            validator
                .Validate(new Box<string?>(null))
                .Errors.Should()
                .ContainSingle()
                .Which.ErrorCode.Should()
                .Be("NotNullValidator");
        }
    }
}
