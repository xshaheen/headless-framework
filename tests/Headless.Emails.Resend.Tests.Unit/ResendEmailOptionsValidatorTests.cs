// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Emails.Resend;

namespace Tests;

public sealed class ResendEmailOptionsValidatorTests
{
    private readonly ResendEmailOptionsValidator _validator = new();

    [Fact]
    public void should_pass_when_valid_options()
    {
        var options = new ResendEmailOptions { ApiKey = "fake-resend-key" };

        _validator.Validate(options).IsValid.Should().BeTrue();
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void should_fail_when_api_key_is_blank(string apiKey)
    {
        var options = new ResendEmailOptions { ApiKey = apiKey };

        _validator.Validate(options).IsValid.Should().BeFalse();
    }

    [Theory]
    [InlineData("")]
    [InlineData("http://api.resend.com")]
    [InlineData("not-a-url")]
    public void should_fail_when_base_url_is_not_https(string baseUrl)
    {
        var options = new ResendEmailOptions { ApiKey = "fake-resend-key", BaseUrl = baseUrl };

        _validator.Validate(options).IsValid.Should().BeFalse();
    }

    [Fact]
    public void should_never_include_api_key_in_to_string()
    {
        var options = new ResendEmailOptions { ApiKey = "fake-secret-value" };

        options.ToString().Should().NotContain("fake-secret-value");
        options.ToString().Should().Contain("https://api.resend.com");
    }
}
