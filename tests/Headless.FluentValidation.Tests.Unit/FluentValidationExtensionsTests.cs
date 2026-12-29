// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text.Json;
using FluentValidation;
using FluentValidation.Results;
using FluentValidation.TestHelper;
using Headless;
using Headless.Primitives;

namespace Tests;

public sealed class FluentValidationExtensionsTests
{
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

    [Fact]
    public void should_convert_a_failure_built_without_a_message()
    {
        var errors = new[] { new ValidationFailure("Name", null) }.ToValidationErrors();

        errors["name"]
            .Should()
            .Equal(new ValidationError(CommonErrorCodes.ValidationFailed, CommonErrorCodes.ValidationFailed));
    }

    [Fact]
    public void should_normalize_null_property_name_to_empty_key_when_converting_validation_errors()
    {
        var failures = new[]
        {
            new ValidationFailure(propertyName: null, errorMessage: "Model invalid."),
            new ValidationFailure(propertyName: "", errorMessage: "Second model error."),
        };

        var errors = failures.ToValidationErrors();

        errors.Should().ContainKey(string.Empty);
        errors[string.Empty].Select(static e => e.Message).Should().Equal("Model invalid.", "Second model error.");

        IEnumerable<ValidationFailure>? nullFailures = null;
        FluentActions.Invoking(() => nullFailures!.ToValidationErrors()).Should().Throw<ArgumentNullException>();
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
                        var descriptor = new ValidationError("order:too_many_items", "Too many items.", ("max", 5));

                        context.AddFailure(descriptor.ToValidationFailure(context.PropertyPath, count));
                    }
                }
            );

        var failure = validator.Validate(new CountModel(Count: 7)).Errors.Single();
        var converted = new[] { failure }.ToValidationErrors();

        failure.AttemptedValue.Should().Be(7);
        converted.Should().ContainKey("count");
        var error = converted["count"].Single();
        error.Code.Should().Be("order:too_many_items");
        error.Message.Should().Be("Too many items.");
        error.Params.Should().NotBeNull().And.ContainKey("max").WhoseValue.Should().Be(5);
    }

    [Fact]
    public void should_carry_the_params_of_the_error_when_a_rule_reports_it()
    {
        // given
        var validator = new InlineValidator<CountModel>();
        validator
            .RuleFor(x => x.Count)
            .Must(count => count <= 5)
            .WithError(() =>
                new ValidationError("order:too_many_items", "Too many items.", ("max", 5), ("unit", null))
            );

        // when
        var error = validator.Validate(new CountModel(Count: 7)).Errors.ToValidationErrors()["count"].Single();

        // then
        error.Code.Should().Be("order:too_many_items");
        error.Message.Should().Be("Too many items.");
        error.Params.Should().Contain("max", 5).And.ContainKey("unit").WhoseValue.Should().BeNull();
    }

    [Fact]
    public void should_give_each_failure_only_the_params_of_its_own_error()
    {
        // given: two rules on one property and one rule per element, which all report in one run
        var validator = new InlineValidator<Box<int[]>>();
        validator
            .RuleFor(x => x.Value)
            .Must(_ => false)
            .WithError(() => new ValidationError("order:too_many_items", "Too many items.", ("max", 5)))
            .Must(_ => false)
            .WithError(() => new ValidationError("order:closed", "The order is closed."));
        var calls = 0;
        validator
            .RuleForEach(x => x.Value)
            .Must(_ => false)
            .WithError(() => new ValidationError("order:bad_item", "Bad item.", ("call", calls++)));
        calls = 0;

        // when
        var errors = validator.Validate(new Box<int[]>([1, 2])).Errors.ToValidationErrors();

        // then
        errors["value"][0].Params.Should().Contain("max", 5);
        errors["value"][1].Params.Should().NotContainKey("max");
        errors["value[0]"].Single().Params.Should().Contain("call", 0).And.NotContainKey("max");
        errors["value[1]"].Single().Params.Should().Contain("call", 1).And.NotContainKey("max");
    }

    [Fact]
    public void should_convert_to_error_without_params_when_descriptor_has_no_params()
    {
        var descriptor = new ValidationError("order:closed", "The order is closed.");

        var failure = descriptor.ToValidationFailure("status");
        var error = new[] { failure }.ToValidationErrors()["status"].Single();

        failure.FormattedMessagePlaceholderValues.Should().BeNull();
        failure.AttemptedValue.Should().BeNull();
        error.Code.Should().Be("order:closed");
        error.Message.Should().Be("The order is closed.");
        error.Params.Should().BeNull();
    }

    [Fact]
    public void should_put_failures_whose_names_differ_only_by_casing_under_one_field()
    {
        var failures = new[]
        {
            new ValidationError("name:required", "Required.").ToValidationFailure("Name"),
            new ValidationError("quantity:range", "Out of range.").ToValidationFailure("Lines[0].Quantity"),
            new ValidationError("name:short", "Too short.").ToValidationFailure("name"),
        };

        var converted = failures.ToValidationErrors();

        converted.Should().HaveCount(2);
        converted["name"].Select(error => error.Code).Should().Equal("name:required", "name:short");
        converted["lines[0].quantity"].Should().ContainSingle();
    }

    [Fact]
    public void should_keep_null_param_value_when_descriptor_param_is_null()
    {
        var descriptor = new ValidationError("order:no_coupon", "No coupon applies.", ("couponCode", null));

        var error = new[] { descriptor.ToValidationFailure("coupon") }.ToValidationErrors()["coupon"].Single();

        error.Params.Should().NotBeNull().And.ContainKey("couponCode").WhoseValue.Should().BeNull();
    }

    [Fact]
    public void should_drop_property_value_and_keep_scalar_params_when_converting_rule_failure()
    {
        var validator = ValidatorAssert.Rule<string>(r => r.Length(3, 5));

        var failure = validator.Validate(new Box<string>("submitted-secret")).Errors.Single();
        var error = new[] { failure }.ToValidationErrors()["value"].Single();

        failure.FormattedMessagePlaceholderValues.Should().ContainKey("PropertyValue");
        error.Params.Should().NotBeNull().And.NotContainKey("propertyValue");
        error.Params!["maxLength"].Should().Be(5);
        error.Params["propertyName"].Should().NotBeNull();
        error.Params.Values.Should().NotContain("submitted-secret");
    }

    [Fact]
    public void should_return_serializable_errors_when_validator_refuses_nested_object_with_null_property()
    {
        var validator = ValidatorAssert.Rule<NameModel>(r => r.Must(name => name.First is not null));
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web) { RespectNullableAnnotations = true };

        var failure = validator.Validate(new Box<NameModel>(new NameModel())).Errors.Single();
        var converted = new[] { failure }.ToValidationErrors();
        var serialize = () => JsonSerializer.Serialize(converted, options);

        var error = converted["value"].Single();
        error.Params.Should().NotBeNull().And.NotContainKey("propertyValue");
        serialize.Should().NotThrow();
    }

    [Fact]
    public void should_drop_non_scalar_param_when_descriptor_param_is_an_object()
    {
        var descriptor = new ValidationError(
            "order:invalid_items",
            "The items are invalid.",
            ("max", 5),
            ("items", new[] { "a", "b" }),
            ("owner", new NameModel())
        );

        var error = new[] { descriptor.ToValidationFailure("items") }.ToValidationErrors()["items"].Single();

        error.Params.Should().NotBeNull();
        error.Params.Should().ContainKey("max").And.NotContainKey("items").And.NotContainKey("owner");
    }

    [Fact]
    public void should_camelize_property_path_param_for_headless_and_custom_error_codes()
    {
        var validator = new InlineValidator<WebsiteModel>();
        validator.RuleFor(x => x.WebsiteUrl).HttpUrl();
        validator.RuleFor(x => x.DisplayName).NotEmpty().WithErrorCode("custom:required");

        var errors = validator.Validate(new WebsiteModel("not-a-url", "")).Errors.ToValidationErrors();

        errors["websiteUrl"].Single().Params.Should().NotBeNull();
        errors["websiteUrl"].Single().Params!["propertyPath"].Should().Be("websiteUrl");
        errors["displayName"].Single().Params.Should().NotBeNull();
        errors["displayName"].Single().Params!["propertyPath"].Should().Be("displayName");
    }

    private sealed record CountModel(int Count);

    private sealed record WebsiteModel(string WebsiteUrl, string DisplayName);

    // Non-nullable on purpose: the serializer refuses to write its null when it respects nullable annotations.
    private sealed class NameModel
    {
        public string First { get; set; } = null!;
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
