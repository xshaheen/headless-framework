// Copyright (c) Mahmoud Shaheen. All rights reserved.

using FluentValidation;
using FluentValidation.Results;
using FluentValidation.TestHelper;
using Headless;
using Headless.Primitives;
using FluentSeverity = FluentValidation.Severity;
using HeadlessValidationSeverity = Headless.Primitives.ValidationSeverity;

namespace Tests;

public sealed class FluentValidationExtensionsTests
{
    [Theory]
    [InlineData(HeadlessValidationSeverity.Information, FluentSeverity.Info)]
    [InlineData(HeadlessValidationSeverity.Warning, FluentSeverity.Warning)]
    [InlineData(HeadlessValidationSeverity.Error, FluentSeverity.Error)]
    public void should_apply_error_descriptor_severity_to_validation_failure(
        HeadlessValidationSeverity descriptorSeverity,
        FluentSeverity expectedSeverity
    )
    {
        var descriptor = new ErrorDescriptor("custom:failure", "Value is required.", descriptorSeverity);
        var validator = ValidatorAssert.Rule<string>(r => r.NotEmpty().WithErrorDescriptor(() => descriptor));

        var failure = validator.Validate(new Box<string>("")).Errors.Single();

        failure.Severity.Should().Be(expectedSeverity);
    }

    [Theory]
    [InlineData(FluentSeverity.Info, HeadlessValidationSeverity.Information)]
    [InlineData(FluentSeverity.Warning, HeadlessValidationSeverity.Warning)]
    [InlineData(FluentSeverity.Error, HeadlessValidationSeverity.Error)]
    public void should_preserve_failure_severity_when_converting_to_error_descriptors(
        FluentSeverity failureSeverity,
        HeadlessValidationSeverity expectedSeverity
    )
    {
        var failure = new ValidationFailure(nameof(Box<string>.Value), "Value is invalid.")
        {
            ErrorCode = "custom:failure",
            Severity = failureSeverity,
        };

        var descriptor = new[] { failure }.ToErrorDescriptors().Single().Value.Single();

        descriptor.Severity.Should().Be(expectedSeverity);
    }

    [Fact]
    public void should_describe_failure_in_current_culture_when_validator_was_built_in_another()
    {
        InlineValidator<Box<string>> validator;

        using (CultureHelper.Use("en", "en"))
        {
            validator = ValidatorAssert.Rule<string>(r => r.OnlyIntegers());
        }

        var invalid = new Box<string>("12a");

        using (CultureHelper.Use("ar", "ar"))
        {
            validator.Validate(invalid).Errors.Single().ErrorMessage.Should().Be("أدخل أرقاماً فقط.");
        }

        using (CultureHelper.Use("en", "en"))
        {
            validator
                .Validate(invalid)
                .Errors.Single()
                .ErrorMessage.Should()
                .Be("The field must contain only numbers.");
        }
    }
}

internal sealed record Box<T>(T Value);

internal static class ValidatorAssert
{
    public static InlineValidator<Box<T>> Rule<T>(Action<IRuleBuilderInitial<Box<T>, T>> configure)
    {
        var validator = new InlineValidator<Box<T>>();
        configure(validator.RuleFor(x => x.Value));

        return validator;
    }

    public static void AssertValid<T>(
        this InlineValidator<Box<T>> validator,
        T value,
        bool isValid,
        string? errorCode = null
    )
    {
        var result = validator.TestValidate(new Box<T>(value));

        if (isValid)
        {
            result.ShouldNotHaveValidationErrorFor(x => x.Value);

            return;
        }

        var continuation = result.ShouldHaveValidationErrorFor(x => x.Value);

        if (errorCode is not null)
        {
            continuation.WithErrorCode(errorCode);
        }
    }
}
