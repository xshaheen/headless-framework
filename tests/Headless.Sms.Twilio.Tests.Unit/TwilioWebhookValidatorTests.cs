// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Security.Cryptography;
using Headless.Hosting;
using Headless.Sms;
using Headless.Sms.Twilio;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

public sealed class TwilioWebhookValidatorTests : TestBase
{
    private const string _AccountSid = "AC0000000000000000000000000000000";
    private const string _AuthToken = "test-webhook-auth-token";
    private const string _CallbackUrl = "https://hooks.example.test/api/twilio/status";

    private static readonly Dictionary<string, string> _Form = new(StringComparer.Ordinal)
    {
        ["MessageSid"] = "SM0123456789abcdef0123456789abcdef",
        ["MessageStatus"] = "delivered",
    };

    [Theory]
    [InlineData(_CallbackUrl, null, _CallbackUrl)]
    [InlineData(_CallbackUrl, "?send=abc-123", $"{_CallbackUrl}?send=abc-123")]
    [InlineData(_CallbackUrl, "send=abc-123", $"{_CallbackUrl}?send=abc-123")]
    [InlineData($"{_CallbackUrl}?tenant=acme", "?tenant=acme&send=abc-123", $"{_CallbackUrl}?tenant=acme&send=abc-123")]
    public void should_accept_valid_twilio_signature_using_configured_callback_url(
        string configuredUrl,
        string? queryString,
        string expectedSignedUrl
    )
    {
        var signature = _Sign(_AuthToken, expectedSignedUrl, _Form);
        var validator = new TwilioWebhookValidator(
            new OptionsMonitorWrapper<TwilioSmsOptions>(
                new TwilioSmsOptions
                {
                    Sid = _AccountSid,
                    AuthToken = _AuthToken,
                    From = "MyApp",
                    StatusCallbackUrl = configuredUrl,
                }
            )
        );

        validator.Validate(queryString, _Form, signature).Should().BeTrue();
    }

    [Fact]
    public void should_reject_tampered_form_query_token_or_missing_signature()
    {
        var signedUrl = $"{_CallbackUrl}?send=abc-123";
        var signature = _Sign(_AuthToken, signedUrl, _Form);
        var validator = new TwilioWebhookValidator(
            new OptionsMonitorWrapper<TwilioSmsOptions>(
                new TwilioSmsOptions
                {
                    Sid = _AccountSid,
                    AuthToken = _AuthToken,
                    From = "MyApp",
                    StatusCallbackUrl = _CallbackUrl,
                }
            )
        );

        var tamperedForm = new Dictionary<string, string>(_Form, StringComparer.Ordinal) { ["MessageStatus"] = "sent" };

        validator.Validate("?send=abc-123", tamperedForm, signature).Should().BeFalse();
        validator.Validate("?send=other", _Form, signature).Should().BeFalse();
        validator.Validate("?send=abc-123", _Form, null).Should().BeFalse();
        validator.Validate("?send=abc-123", _Form, "").Should().BeFalse();
        TwilioWebhookValidator
            .Validate("wrong-token", _CallbackUrl, "?send=abc-123", _Form, signature)
            .Should()
            .BeFalse();
    }

    [Fact]
    public void should_return_false_when_auth_token_or_callback_url_is_not_configured()
    {
        var signature = _Sign(_AuthToken, _CallbackUrl, _Form);

        var noToken = new TwilioWebhookValidator(
            new OptionsMonitorWrapper<TwilioSmsOptions>(
                new TwilioSmsOptions
                {
                    Sid = _AccountSid,
                    From = "MyApp",
                    StatusCallbackUrl = _CallbackUrl,
                }
            )
        );
        var noUrl = new TwilioWebhookValidator(
            new OptionsMonitorWrapper<TwilioSmsOptions>(
                new TwilioSmsOptions
                {
                    Sid = _AccountSid,
                    AuthToken = _AuthToken,
                    From = "MyApp",
                }
            )
        );

        noToken.Validate(null, _Form, signature).Should().BeFalse();
        noUrl.Validate(null, _Form, signature).Should().BeFalse();
    }

    [Fact]
    public void should_isolate_keyed_webhook_validators_across_named_twilio_instances()
    {
        var services = new ServiceCollection();
        services.AddHeadlessSms(setup =>
        {
            setup.UseTwilio(options =>
            {
                options.Sid = _AccountSid;
                options.AuthToken = "default-token";
                options.From = "DefaultApp";
                options.StatusCallbackUrl = "https://hooks.example.test/default";
            });
            setup.AddNamed(
                "otp",
                instance =>
                    instance.UseTwilio(options =>
                    {
                        options.Sid = _AccountSid;
                        options.AuthToken = "otp-token";
                        options.From = "OtpApp";
                        options.StatusCallbackUrl = "https://hooks.example.test/otp";
                    })
            );
        });

        using var provider = services.BuildServiceProvider();

        var defaultValidator = provider.GetRequiredService<ITwilioWebhookValidator>();
        var otpValidator = provider.GetRequiredKeyedService<ITwilioWebhookValidator>("otp");

        var defaultSig = _Sign("default-token", "https://hooks.example.test/default", _Form);
        var otpSig = _Sign("otp-token", "https://hooks.example.test/otp", _Form);

        defaultValidator.Validate(null, _Form, defaultSig).Should().BeTrue();
        defaultValidator.Validate(null, _Form, otpSig).Should().BeFalse();
        otpValidator.Validate(null, _Form, otpSig).Should().BeTrue();
        otpValidator.Validate(null, _Form, defaultSig).Should().BeFalse();
    }

    [Fact]
    public void should_reject_null_form_parameters()
    {
        var act = () => TwilioWebhookValidator.Validate(_AuthToken, _CallbackUrl, null, null!, "sig");

        act.Should().Throw<ArgumentNullException>();
    }

    private static string _Sign(string authToken, string url, IReadOnlyDictionary<string, string> form)
    {
        var sb = new StringBuilder(url);

        foreach (var pair in form.OrderBy(static p => p.Key, StringComparer.Ordinal))
        {
            sb.Append(pair.Key).Append(pair.Value);
        }

#pragma warning disable CA5350 // Twilio signs X-Twilio-Signature webhooks with HMAC-SHA1.
        using var hmac = new HMACSHA1(Encoding.UTF8.GetBytes(authToken));
#pragma warning restore CA5350
        var hash = hmac.ComputeHash(Encoding.UTF8.GetBytes(sb.ToString()));

        return Convert.ToBase64String(hash);
    }
}
