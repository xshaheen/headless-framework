// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Sms;
using Headless.Sms.Twilio;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Tests;

public sealed class TwilioSetupTests
{
    private const string _ValidSid = "AC0000000000000000000000000000000";
    private const string _ValidMessagingServiceSid = "MG0123456789abcdef0123456789abcdef";
    private static readonly string _ValidApiKeySid = $"SK{new string('a', 32)}";

    [Fact]
    public void action_overload_configures_options()
    {
        var services = new ServiceCollection();
        services.AddHeadlessSms(setup =>
            setup.UseTwilio(options =>
            {
                options.Sid = _ValidSid;
                options.AuthToken = "token";
                options.From = "+15551234567";
                options.StatusCallbackUrl = "https://hooks.example.test/twilio/status";
                options.StatusCallbackMessageIdQueryParameter = "send";
                options.ContentRetention = TwilioContentRetention.Discard;
                options.AddressRetention = TwilioAddressRetention.Obfuscate;
                options.ValidityPeriod = TimeSpan.FromMinutes(5);
                options.SmartEncoded = true;
            })
        );

        using var provider = services.BuildServiceProvider();

        var options = provider.GetRequiredService<IOptionsMonitor<TwilioSmsOptions>>().CurrentValue;

        options.Sid.Should().Be(_ValidSid);
        options.AuthToken.Should().Be("token");
        options.From.Should().Be("+15551234567");
        options.StatusCallbackUrl.Should().Be("https://hooks.example.test/twilio/status");
        options.StatusCallbackMessageIdQueryParameter.Should().Be("send");
        options.ContentRetention.Should().Be(TwilioContentRetention.Discard);
        options.AddressRetention.Should().Be(TwilioAddressRetention.Obfuscate);
        options.ValidityPeriod.Should().Be(TimeSpan.FromMinutes(5));
        options.SmartEncoded.Should().BeTrue();
        provider.GetRequiredService<ITwilioWebhookValidator>().Should().BeOfType<TwilioWebhookValidator>();
    }

    [Fact]
    public void should_not_register_bulk_sender_through_setup()
    {
        var services = new ServiceCollection();
        services.AddHeadlessSms(setup =>
            setup.UseTwilio(_Config(("Sid", _ValidSid), ("AuthToken", "token"), ("From", "+15551234567")))
        );

        using var provider = services.BuildServiceProvider();

        provider.GetService<IBulkSmsSender>().Should().BeNull();
    }

    [Fact]
    public void should_accept_api_key_credentials_without_auth_token()
    {
        var services = new ServiceCollection();
        services.AddHeadlessSms(setup =>
            setup.UseTwilio(options =>
            {
                options.Sid = _ValidSid;
                options.ApiKeySid = _ValidApiKeySid;
                options.ApiKeySecret = "api-key-secret";
                options.From = "MyApp";
            })
        );

        using var provider = services.BuildServiceProvider();

        var act = () => provider.GetRequiredService<IOptions<TwilioSmsOptions>>().Value;

        act.Should().NotThrow();
    }

    [Theory]
    [InlineData(null, null, null)]
    [InlineData("", null, null)]
    [InlineData(null, "SKshort", "secret")]
    [InlineData(null, "USE_VALID_SK", null)]
    [InlineData(null, "USE_VALID_SK", "")]
    [InlineData(null, null, "secret")]
    [InlineData("token", "USE_VALID_SK", null)]
    [InlineData("token", null, "secret")]
    public void should_reject_invalid_credential_combinations(
        string? authToken,
        string? apiKeySid,
        string? apiKeySecret
    )
    {
        var resolvedKeySid = string.Equals(apiKeySid, "USE_VALID_SK", StringComparison.Ordinal)
            ? _ValidApiKeySid
            : apiKeySid;

        var services = new ServiceCollection();
        services.AddHeadlessSms(setup =>
            setup.UseTwilio(options =>
            {
                options.Sid = _ValidSid;
                options.AuthToken = authToken;
                options.ApiKeySid = resolvedKeySid;
                options.ApiKeySecret = apiKeySecret;
                options.From = "MyApp";
            })
        );

        using var provider = services.BuildServiceProvider();

        var act = () => provider.GetRequiredService<IOptions<TwilioSmsOptions>>().Value;

        act.Should().Throw<OptionsValidationException>();
    }

    [Theory]
    [InlineData("+15551234567", null)]
    [InlineData("MyApp", null)]
    [InlineData("My App 1", null)]
    [InlineData("A", null)]
    [InlineData("A2345678901", null)]
    [InlineData(null, _ValidMessagingServiceSid)]
    [InlineData("MyApp", _ValidMessagingServiceSid)]
    public void should_accept_valid_sender_configurations(string? from, string? messagingServiceSid)
    {
        var services = new ServiceCollection();
        services.AddHeadlessSms(setup =>
            setup.UseTwilio(options =>
            {
                options.Sid = _ValidSid;
                options.AuthToken = "token";
                options.From = from;
                options.MessagingServiceSid = messagingServiceSid;
            })
        );

        using var provider = services.BuildServiceProvider();

        var act = () => provider.GetRequiredService<IOptions<TwilioSmsOptions>>().Value;

        act.Should().NotThrow();
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("", null)]
    [InlineData("+20 101 234", null)]
    [InlineData("123456", null)]
    [InlineData("TwelveLetter", null)]
    [InlineData(" MyApp", null)]
    [InlineData("MyApp ", null)]
    [InlineData(null, "AC0000000000000000000000000000000")]
    [InlineData(null, "MGshort")]
    public void should_reject_invalid_sender_configurations(string? from, string? messagingServiceSid)
    {
        var services = new ServiceCollection();
        services.AddHeadlessSms(setup =>
            setup.UseTwilio(options =>
            {
                options.Sid = _ValidSid;
                options.AuthToken = "token";
                options.From = from;
                options.MessagingServiceSid = messagingServiceSid;
            })
        );

        using var provider = services.BuildServiceProvider();

        var act = () => provider.GetRequiredService<IOptions<TwilioSmsOptions>>().Value;

        act.Should().Throw<OptionsValidationException>();
    }

    [Theory]
    [InlineData("http://hooks.example.test/twilio/status", null)]
    [InlineData("https://user:pass@hooks.example.test/twilio/status", null)]
    [InlineData("https://hooks.example.test/twilio/status#frag", null)]
    [InlineData("not-a-url", null)]
    [InlineData("", null)]
    [InlineData(null, "send")]
    [InlineData("https://hooks.example.test/twilio/status", "")]
    public void should_reject_invalid_status_callback_configurations(string? callbackUrl, string? queryParameter)
    {
        var services = new ServiceCollection();
        services.AddHeadlessSms(setup =>
            setup.UseTwilio(options =>
            {
                options.Sid = _ValidSid;
                options.AuthToken = "token";
                options.From = "MyApp";
                options.StatusCallbackUrl = callbackUrl;
                options.StatusCallbackMessageIdQueryParameter = queryParameter;
            })
        );

        using var provider = services.BuildServiceProvider();

        var act = () => provider.GetRequiredService<IOptions<TwilioSmsOptions>>().Value;

        act.Should().Throw<OptionsValidationException>();
    }

    [Fact]
    public void should_reject_invalid_retention_enum_values()
    {
        var services = new ServiceCollection();
        services.AddHeadlessSms(setup =>
            setup.UseTwilio(options =>
            {
                options.Sid = _ValidSid;
                options.AuthToken = "token";
                options.From = "MyApp";
                options.ContentRetention = (TwilioContentRetention)99;
                options.AddressRetention = (TwilioAddressRetention)99;
            })
        );

        using var provider = services.BuildServiceProvider();

        var act = () => provider.GetRequiredService<IOptions<TwilioSmsOptions>>().Value;

        act.Should().Throw<OptionsValidationException>();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1000)]
    [InlineData(500)]
    [InlineData(1500)]
    [InlineData(36_001_000)]
    public void should_reject_invalid_validity_period(int milliseconds)
    {
        var services = new ServiceCollection();
        services.AddHeadlessSms(setup =>
            setup.UseTwilio(options =>
            {
                options.Sid = _ValidSid;
                options.AuthToken = "token";
                options.From = "MyApp";
                options.ValidityPeriod = TimeSpan.FromMilliseconds(milliseconds);
            })
        );

        using var provider = services.BuildServiceProvider();

        var act = () => provider.GetRequiredService<IOptions<TwilioSmsOptions>>().Value;

        act.Should().Throw<OptionsValidationException>();
    }

    [Fact]
    public void should_reject_shorten_urls_without_messaging_service_sid()
    {
        var services = new ServiceCollection();
        services.AddHeadlessSms(setup =>
            setup.UseTwilio(options =>
            {
                options.Sid = _ValidSid;
                options.AuthToken = "token";
                options.From = "MyApp";
                options.ShortenUrls = true;
            })
        );

        using var provider = services.BuildServiceProvider();

        var act = () => provider.GetRequiredService<IOptions<TwilioSmsOptions>>().Value;

        act.Should().Throw<OptionsValidationException>();
    }

    [Theory]
    [InlineData("", null)]
    [InlineData(null, "")]
    public void should_reject_empty_region_or_edge(string? region, string? edge)
    {
        var services = new ServiceCollection();
        services.AddHeadlessSms(setup =>
            setup.UseTwilio(options =>
            {
                options.Sid = _ValidSid;
                options.AuthToken = "token";
                options.From = "MyApp";
                options.Region = region;
                options.Edge = edge;
            })
        );

        using var provider = services.BuildServiceProvider();

        var act = () => provider.GetRequiredService<IOptions<TwilioSmsOptions>>().Value;

        act.Should().Throw<OptionsValidationException>();
    }

    private static IConfiguration _Config(params (string Key, string Value)[] values)
    {
        return new ConfigurationBuilder()
            .AddInMemoryCollection(
                values.Select(static item => new KeyValuePair<string, string?>(item.Key, item.Value))
            )
            .Build();
    }
}
