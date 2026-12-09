// Copyright (c) Mahmoud Shaheen. All rights reserved.

using FluentValidation;
using FluentValidation.Results;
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
        var validator = new InlineValidator<TestModel>();
        var descriptor = new ErrorDescriptor("custom:failure", "Value is required.", descriptorSeverity);
        validator.RuleFor(x => x.Value).NotEmpty().WithErrorDescriptor(() => descriptor);

        var failure = validator.Validate(new TestModel(Value: "")).Errors.Single();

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
        var failure = new ValidationFailure(nameof(TestModel.Value), "Value is invalid.")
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
        var validator = new InlineValidator<TestModel>();

        using (CultureHelper.Use("en", "en"))
        {
            validator.RuleFor(x => x.Value).OnlyIntegers();
        }

        var invalid = new TestModel(Value: "12a");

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

    [Fact]
    public void should_keep_descriptor_params_in_converted_errors_when_custom_rule_adds_descriptor_failure()
    {
        var validator = new InlineValidator<CountModel>();
        validator
            .RuleFor(x => x.Count)
            .Custom(
                (count, context) =>
                {
                    if (count > 5)
                    {
                        var descriptor = new ErrorDescriptor(
                            "order:too_many_items",
                            "Too many items.",
                            HeadlessValidationSeverity.Warning,
                            ("max", 5)
                        );

                        context.AddFailure(descriptor.ToValidationFailure(context.PropertyPath, count));
                    }
                }
            );

        var failure = validator.Validate(new CountModel(Count: 7)).Errors.Single();
        var converted = new[] { failure }.ToErrorDescriptors();

        failure.AttemptedValue.Should().Be(7);
        failure.Severity.Should().Be(FluentSeverity.Warning);
        converted.Should().ContainKey("count");
        var error = converted["count"].Single();
        error.Code.Should().Be("order:too_many_items");
        error.Description.Should().Be("Too many items.");
        error.Severity.Should().Be(HeadlessValidationSeverity.Warning);
        error.Params.Should().NotBeNull().And.ContainKey("max").WhoseValue.Should().Be(5);
    }

    [Fact]
    public void should_convert_to_error_without_params_when_descriptor_has_no_params()
    {
        var descriptor = new ErrorDescriptor("order:closed", "The order is closed.");

        var failure = descriptor.ToValidationFailure("status");
        var error = new[] { failure }.ToErrorDescriptors()["status"].Single();

        failure.FormattedMessagePlaceholderValues.Should().BeNull();
        failure.AttemptedValue.Should().BeNull();
        error.Code.Should().Be("order:closed");
        error.Description.Should().Be("The order is closed.");
        error.Params.Should().BeNull();
    }

    [Fact]
    public void should_keep_null_param_value_when_descriptor_param_is_null()
    {
        var descriptor = new ErrorDescriptor("order:no_coupon", "No coupon applies.", ("couponCode", null));

        var error = new[] { descriptor.ToValidationFailure("coupon") }.ToErrorDescriptors()["coupon"].Single();

        error.Params.Should().NotBeNull().And.ContainKey("couponCode").WhoseValue.Should().BeNull();
    }

    private sealed record TestModel(string Value);

    private sealed record CountModel(int Count);
}
