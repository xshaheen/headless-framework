// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Buffers.Text;
using Headless.PushNotifications.WebPush;
using Headless.Testing.Tests;

namespace Tests;

public sealed class WebPushOptionsValidatorTests : TestBase
{
    private readonly WebPushOptionsValidator _validator = new();

    private static WebPushOptions _ValidOptions()
    {
        var keys = WebPushTestRig.CreateVapidKeyPair();

        return new WebPushOptions
        {
            Subject = "mailto:ops@example.com",
            PublicKey = keys.PublicKey,
            PrivateKey = keys.PrivateKey,
        };
    }

    [Fact]
    public void should_accept_valid_mailto_and_https_subjects()
    {
        var mailto = _ValidOptions();
        var https = _ValidOptions();
        https.Subject = "https://app.example.com/contact";

        _validator.Validate(mailto).IsValid.Should().BeTrue();
        _validator.Validate(https).IsValid.Should().BeTrue();
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("http://app.example.com")]
    [InlineData("ftp://app.example.com")]
    [InlineData("mailto:")]
    [InlineData("mailto:not-an-email")]
    [InlineData("mailto:@example.com")]
    [InlineData("mailto:ops@")]
    [InlineData("mailto:ops@example.com extra")]
    [InlineData("not a uri")]
    public void should_reject_invalid_subject(string subject)
    {
        var options = _ValidOptions();
        options.Subject = subject;

        var result = _validator.Validate(options);

        result.IsValid.Should().BeFalse();
        result.Errors.Should().Contain(e => e.PropertyName == nameof(WebPushOptions.Subject));
    }

    [Fact]
    public void should_reject_missing_or_malformed_keys_without_leaking_key_values()
    {
        var options = _ValidOptions();
        var badPrivateKey = "NOT_A_VALID_PRIVATE_KEY_SECRET_VALUE_12345";
        var badPublicKey = "NOT_A_VALID_PUBLIC_KEY_SECRET_VALUE_67890";
        options.PrivateKey = badPrivateKey;
        options.PublicKey = badPublicKey;

        var result = _validator.Validate(options);

        result.IsValid.Should().BeFalse();
        result.Errors.Should().Contain(e => e.PropertyName == nameof(WebPushOptions.PublicKey));
        result.Errors.Should().Contain(e => e.PropertyName == nameof(WebPushOptions.PrivateKey));
        string.Join('\n', result.Errors.Select(e => e.ErrorMessage))
            .Should()
            .NotContain(badPrivateKey)
            .And.NotContain(badPublicKey);
    }

    [Fact]
    public void should_reject_mismatched_vapid_key_pair()
    {
        var pair1 = WebPushTestRig.CreateVapidKeyPair();
        var pair2 = WebPushTestRig.CreateVapidKeyPair();
        var options = new WebPushOptions
        {
            Subject = "mailto:ops@example.com",
            PublicKey = pair1.PublicKey,
            PrivateKey = pair2.PrivateKey,
        };

        var result = _validator.Validate(options);

        result.IsValid.Should().BeFalse();
        result.Errors.Should().Contain(e => e.ErrorMessage.Contains("does not match", StringComparison.Ordinal));
        string.Join('\n', result.Errors.Select(e => e.ErrorMessage))
            .Should()
            .NotContain(pair1.PublicKey)
            .And.NotContain(pair2.PrivateKey);
    }

    [Fact]
    public void should_reject_all_zero_private_key_and_off_curve_public_key()
    {
        var options = _ValidOptions();
        options.PrivateKey = Base64Url.EncodeToString(new byte[32]);
        var bogusPublic = new byte[65];
        bogusPublic[0] = 0x04;
        options.PublicKey = Base64Url.EncodeToString(bogusPublic);

        var result = _validator.Validate(options);

        result.IsValid.Should().BeFalse();
        result.Errors.Should().Contain(e => e.PropertyName == nameof(WebPushOptions.PublicKey));
        result.Errors.Should().Contain(e => e.PropertyName == nameof(WebPushOptions.PrivateKey));
    }

    [Fact]
    public void should_reject_out_of_range_ttl_urgency_token_lifetime_and_concurrency()
    {
        var options = _ValidOptions();
        options.DefaultTimeToLive = TimeSpan.FromDays(29);
        options.DefaultUrgency = (WebPushUrgency)99;
        options.TokenLifetime = TimeSpan.FromHours(25);
        options.MaxConcurrency = 0;

        var result = _validator.Validate(options);

        result.IsValid.Should().BeFalse();
        result.Errors.Should().Contain(e => e.PropertyName == nameof(WebPushOptions.DefaultTimeToLive));
        result.Errors.Should().Contain(e => e.PropertyName == nameof(WebPushOptions.DefaultUrgency));
        result.Errors.Should().Contain(e => e.PropertyName == nameof(WebPushOptions.TokenLifetime));
        result.Errors.Should().Contain(e => e.PropertyName == nameof(WebPushOptions.MaxConcurrency));
    }

    [Fact]
    public void should_redact_keys_in_to_string()
    {
        var options = _ValidOptions();

        var text = options.ToString();

        text.Should().Contain("PublicKey = [REDACTED]");
        text.Should().Contain("PrivateKey = [REDACTED]");
        text.Should().NotContain(options.PublicKey);
        text.Should().NotContain(options.PrivateKey);

        var json = System.Text.Json.JsonSerializer.Serialize(options);
        json.Should().NotContain(options.PrivateKey);
    }

    [Fact]
    public void should_generate_valid_fixed_width_vapid_key_pairs_with_redacted_string_and_ignored_private_json()
    {
        for (var i = 0; i < 200; i++)
        {
            var generated = WebPushVapidKeyPair.Generate();

            var publicBytes = Base64Url.DecodeFromChars(generated.PublicKey);
            var privateBytes = Base64Url.DecodeFromChars(generated.PrivateKey);

            publicBytes.Should().HaveCount(65);
            publicBytes[0].Should().Be(0x04);
            privateBytes.Should().HaveCount(32);

            var options = new WebPushOptions
            {
                Subject = "mailto:ops@example.com",
                PublicKey = generated.PublicKey,
                PrivateKey = generated.PrivateKey,
            };
            _validator.Validate(options).IsValid.Should().BeTrue();
        }

        var sample = WebPushVapidKeyPair.Generate();
        sample.ToString().Should().NotContain(sample.PublicKey).And.NotContain(sample.PrivateKey);

        var json = System.Text.Json.JsonSerializer.Serialize(sample);
        json.Should().Contain(sample.PublicKey).And.NotContain(sample.PrivateKey);
    }
}
