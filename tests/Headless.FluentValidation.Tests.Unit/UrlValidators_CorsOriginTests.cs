// Copyright (c) Mahmoud Shaheen. All rights reserved.

using FluentValidation;
using FluentValidation.TestHelper;
using FluentSeverity = FluentValidation.Severity;

namespace Tests;

public sealed class UrlValidatorsCorsOriginTests
{
    private static readonly InlineValidator<Box<string?>> _Validator = ValidatorAssert.Rule<string?>(r =>
        r.CorsOrigin()
    );

    [Theory]
    [InlineData(null, null)]
    [InlineData("*", null)]
    [InlineData("http://example.com", null)]
    [InlineData("https://example.com", null)]
    [InlineData("https://example.com:8443", null)]
    [InlineData("https://[::1]:8443", null)]
    [InlineData("not-an-origin", "g:invalid_origin_format")]
    [InlineData("://example.com", "g:invalid_origin_format")]
    // Regression: a non-http(s) absolute scheme previously threw NullReferenceException while
    // writing the scheme into the message of a freshly-constructed ValidationFailure.
    [InlineData("ftp://example.com", "g:invalid_origin_scheme")]
    [InlineData("ws://example.com", "g:invalid_origin_scheme")]
    [InlineData("file://example.com", "g:invalid_origin_scheme")]
    // Regression: an Origin (RFC 6454) is scheme://host[:port] only and must not carry userinfo.
    [InlineData("http://user@example.com", "g:invalid_origin_format")]
    [InlineData("http://user:pass@example.com", "g:invalid_origin_format")]
    [InlineData("https://@example.com", "g:invalid_origin_format")]
    [InlineData("http://example.com/path", "g:invalid_origin_path")]
    [InlineData("https://example.com/.", "g:invalid_origin_path")]
    [InlineData("https://example.com/a/..", "g:invalid_origin_path")]
    [InlineData("https://example.com\\", "g:invalid_origin_format")]
    [InlineData("https://example.com/\\", "g:invalid_origin_path")]
    [InlineData("http://example.com?query=1", "g:invalid_origin_path")]
    [InlineData("http://example.com#fragment", "g:invalid_origin_path")]
    [InlineData("http://example.com/", "g:invalid_origin_trailing_slash")]
    // Uri.TryCreate trims surrounding whitespace, so a padded origin would otherwise validate but never
    // match a real (ordinal-compared) Origin header.
    [InlineData(" http://example.com", "g:invalid_origin_format")]
    [InlineData("http://example.com ", "g:invalid_origin_format")]
    [InlineData("http://example.com\t", "g:invalid_origin_format")]
    public void should_validate_cors_origin(string? origin, string? expectedErrorCode)
    {
        var result = _Validator.TestValidate(new Box<string?>(origin));

        if (expectedErrorCode is null)
        {
            result.ShouldNotHaveValidationErrorFor(x => x.Value);

            return;
        }

        result
            .ShouldHaveValidationErrorFor(x => x.Value)
            .WithErrorCode(expectedErrorCode)
            .WithSeverity(FluentSeverity.Error);
    }

    [Fact]
    public void should_substitute_placeholders_in_failure_messages()
    {
        var formatFailure = _Validator
            .TestValidate(new Box<string?>("not-an-origin"))
            .Errors.Single(e => string.Equals(e.PropertyName, nameof(Box<string?>.Value), StringComparison.Ordinal));
        formatFailure.ErrorMessage.Should().Contain("not-an-origin").And.NotContain("{PropertyValue}");

        var schemeFailure = _Validator
            .TestValidate(new Box<string?>("ftp://example.com"))
            .Errors.Single(e => string.Equals(e.PropertyName, nameof(Box<string?>.Value), StringComparison.Ordinal));
        schemeFailure.ErrorMessage.Should().Be("The origin must use the HTTP or HTTPS scheme. Found: ftp.");
    }

    [Fact]
    public void should_carry_the_scheme_but_not_the_origin_as_params_in_the_converted_error()
    {
        var formatError = _Validator
            .TestValidate(new Box<string?>("not-an-origin"))
            .Errors.ToValidationErrors()["value"]
            .Single();
        formatError.Params.Should().BeNull();

        var schemeError = _Validator
            .TestValidate(new Box<string?>("ftp://example.com"))
            .Errors.ToValidationErrors()["value"]
            .Single();
        schemeError.Params.Should().NotBeNull().And.NotContainKey("propertyValue");
        schemeError.Params.Should().ContainKey("scheme").WhoseValue.Should().Be("ftp");
    }
}
