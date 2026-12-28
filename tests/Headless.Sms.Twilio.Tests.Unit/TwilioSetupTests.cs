// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Sms;
using Headless.Sms.Twilio;
using Headless.Testing.Tests;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http;
using Microsoft.Extensions.Options;

namespace Tests;

public sealed class TwilioSetupTests : TestBase
{
    private const string _ValidSid = "AC0000000000000000000000000000000";
    private const string _ValidMessagingServiceSid = "MG0123456789abcdef0123456789abcdef";
    private static readonly string _ValidApiKeySid = $"SK{new string('a', 32)}";

    [Fact]
    public void action_overload_configures_options()
    {
        using var provider = _BuildProvider(static setup =>
            setup.UseTwilio(static options =>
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
        using var provider = _BuildProvider(setup =>
            setup.UseTwilio(_Config(("Sid", _ValidSid), ("AuthToken", "token"), ("From", "+15551234567")))
        );

        provider.GetService<IBulkSmsSender>().Should().BeNull();
    }

    [Fact]
    public void should_bound_connection_lifetime_and_disable_redirects_on_default_primary_handler()
    {
        // given
        using var provider = _BuildProvider(setup =>
            setup.UseTwilio(_Config(("Sid", _ValidSid), ("AuthToken", "token"), ("From", "+15551234567")))
        );

        // when
        using var primaryHandler = _BuildPrimaryHandler(provider, out var factoryOptions);

        // then
        factoryOptions.HandlerLifetime.Should().Be(Timeout.InfiniteTimeSpan);
        var sockets = primaryHandler.Should().BeOfType<SocketsHttpHandler>().Subject;
        sockets.PooledConnectionLifetime.Should().Be(TimeSpan.FromMinutes(2));
        sockets.AllowAutoRedirect.Should().BeFalse();
    }

    [Fact]
    public void should_keep_host_primary_handler_registered_before_twilio_and_bound_its_lifetime()
    {
        // given
        var hostHandler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            ConnectTimeout = TimeSpan.FromSeconds(7),
        };
        using var provider = _BuildProvider(
            setup => setup.UseTwilio(_Config(("Sid", _ValidSid), ("AuthToken", "token"), ("From", "+15551234567"))),
            beforeSms: services =>
                services
                    .AddHttpClient(SetupTwilio.GetHttpClientName(null))
                    .ConfigurePrimaryHttpMessageHandler(() => hostHandler)
        );

        // when
        using var primaryHandler = _BuildPrimaryHandler(provider, out _);

        // then
        primaryHandler.Should().BeSameAs(hostHandler);
        hostHandler.ConnectTimeout.Should().Be(TimeSpan.FromSeconds(7));
        hostHandler.AllowAutoRedirect.Should().BeFalse();
        hostHandler.PooledConnectionLifetime.Should().Be(TimeSpan.FromMinutes(2));
    }

    [Fact]
    public void should_keep_host_primary_handler_registered_after_twilio_and_never_follow_redirects()
    {
        // given
        var hostHandler = new SocketsHttpHandler
        {
            AllowAutoRedirect = true,
            ConnectTimeout = TimeSpan.FromSeconds(7),
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        };
        using var provider = _BuildProvider(
            setup => setup.UseTwilio(_Config(("Sid", _ValidSid), ("AuthToken", "token"), ("From", "+15551234567"))),
            afterSms: services =>
                services
                    .AddHttpClient(SetupTwilio.GetHttpClientName(null))
                    .ConfigurePrimaryHttpMessageHandler(() => hostHandler)
        );

        // when
        using var primaryHandler = _BuildPrimaryHandler(provider, out _);

        // then
        primaryHandler.Should().BeSameAs(hostHandler);
        hostHandler.ConnectTimeout.Should().Be(TimeSpan.FromSeconds(7));
        hostHandler.PooledConnectionLifetime.Should().Be(TimeSpan.FromMinutes(5));
        hostHandler.AllowAutoRedirect.Should().BeFalse();
    }

    [Fact]
    public void should_disable_redirects_on_host_http_client_handler()
    {
        // given
        var hostHandler = new HttpClientHandler { AllowAutoRedirect = true, MaxConnectionsPerServer = 3 };
        using var provider = _BuildProvider(
            setup => setup.UseTwilio(_Config(("Sid", _ValidSid), ("AuthToken", "token"), ("From", "+15551234567"))),
            afterSms: services =>
                services
                    .AddHttpClient(SetupTwilio.GetHttpClientName(null))
                    .ConfigurePrimaryHttpMessageHandler(() => hostHandler)
        );

        // when
        using var primaryHandler = _BuildPrimaryHandler(provider, out _);

        // then
        primaryHandler.Should().BeSameAs(hostHandler);
        hostHandler.MaxConnectionsPerServer.Should().Be(3);
        hostHandler.AllowAutoRedirect.Should().BeFalse();
    }

    [Fact]
    public void should_accept_api_key_credentials_without_auth_token()
    {
        var act = () =>
            _ValidateOptions(static options =>
            {
                options.AuthToken = null;
                options.ApiKeySid = _ValidApiKeySid;
                options.ApiKeySecret = "api-key-secret";
            });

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
    [InlineData(null, "USE_VALID_SK_NEWLINE", "secret")]
    public void should_reject_invalid_credential_combinations(
        string? authToken,
        string? apiKeySid,
        string? apiKeySecret
    )
    {
        var resolvedKeySid = apiKeySid switch
        {
            "USE_VALID_SK" => _ValidApiKeySid,
            "USE_VALID_SK_NEWLINE" => _ValidApiKeySid + "\n",
            _ => apiKeySid,
        };

        var act = () =>
            _ValidateOptions(options =>
            {
                options.AuthToken = authToken;
                options.ApiKeySid = resolvedKeySid;
                options.ApiKeySecret = apiKeySecret;
            });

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
        var act = () =>
            _ValidateOptions(options =>
            {
                options.From = from;
                options.MessagingServiceSid = messagingServiceSid;
            });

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
    [InlineData("+15551234567\n", null)]
    [InlineData("MyApp\n", null)]
    [InlineData(null, "AC0000000000000000000000000000000")]
    [InlineData(null, "MGshort")]
    [InlineData(null, _ValidMessagingServiceSid + "\n")]
    public void should_reject_invalid_sender_configurations(string? from, string? messagingServiceSid)
    {
        var act = () =>
            _ValidateOptions(options =>
            {
                options.From = from;
                options.MessagingServiceSid = messagingServiceSid;
            });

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
        var act = () =>
            _ValidateOptions(options =>
            {
                options.StatusCallbackUrl = callbackUrl;
                options.StatusCallbackMessageIdQueryParameter = queryParameter;
            });

        act.Should().Throw<OptionsValidationException>();
    }

    [Fact]
    public void should_reject_invalid_retention_enum_values()
    {
        var act = () =>
            _ValidateOptions(static options =>
            {
                options.ContentRetention = (TwilioContentRetention)99;
                options.AddressRetention = (TwilioAddressRetention)99;
            });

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
        var act = () => _ValidateOptions(options => options.ValidityPeriod = TimeSpan.FromMilliseconds(milliseconds));

        act.Should().Throw<OptionsValidationException>();
    }

    [Fact]
    public void should_reject_shorten_urls_without_messaging_service_sid()
    {
        var act = () => _ValidateOptions(static options => options.ShortenUrls = true);

        act.Should().Throw<OptionsValidationException>();
    }

    [Theory]
    [InlineData("", null)]
    [InlineData(null, "")]
    public void should_reject_empty_region_or_edge(string? region, string? edge)
    {
        var act = () =>
            _ValidateOptions(options =>
            {
                options.Region = region;
                options.Edge = edge;
            });

        act.Should().Throw<OptionsValidationException>();
    }

    [Fact]
    public async Task should_name_configuration_key_when_twilio_bound_from_section_with_invalid_from()
    {
        // given
        var configuration = _Config(
            ("Sms:Twilio:Sid", _ValidSid),
            ("Sms:Twilio:AuthToken", "token"),
            ("Sms:Twilio:From", "123456")
        );

        using var provider = _BuildProvider(setup => setup.UseTwilio(configuration.GetSection("Sms:Twilio")));

        // when
        var act = () => provider.GetRequiredService<IAsyncStartupValidator>().ValidateAsync(AbortToken);

        // then
        (await act.Should().ThrowAsync<OptionsValidationException>()).WithMessage("*Sms:Twilio:From*");
    }

    [Fact]
    public async Task should_name_distinct_configuration_keys_for_named_twilio_instances()
    {
        // given
        var configuration = _Config(
            ("Sms:Primary:Sid", _ValidSid),
            ("Sms:Primary:AuthToken", "token"),
            ("Sms:Primary:From", "+15551234567"),
            ("Sms:Fallback:Sid", _ValidSid),
            ("Sms:Fallback:AuthToken", "token"),
            ("Sms:Fallback:From", "123456")
        );

        using var provider = _BuildProvider(setup =>
            setup
                .AddNamed("primary", i => i.UseTwilio(configuration.GetSection("Sms:Primary")))
                .AddNamed("fallback", i => i.UseTwilio(configuration.GetSection("Sms:Fallback")))
        );

        // when
        var act = () => provider.GetRequiredService<IAsyncStartupValidator>().ValidateAsync(AbortToken);

        // then
        (await act.Should().ThrowAsync<OptionsValidationException>())
            .WithMessage("*Sms:Fallback:From*")
            .Which.Message.Should()
            .NotContain("Sms:Primary");
    }

    [Fact]
    public async Task should_keep_type_and_property_name_when_twilio_configured_only_by_delegate()
    {
        // given
        using var provider = _BuildProvider(setup =>
            setup.UseTwilio(options =>
            {
                options.Sid = _ValidSid;
                options.AuthToken = "token";
                options.From = "123456";
            })
        );

        // when
        var act = () => provider.GetRequiredService<IAsyncStartupValidator>().ValidateAsync(AbortToken);

        // then
        (await act.Should().ThrowAsync<OptionsValidationException>()).WithMessage("*TwilioSmsOptions.From*");
    }

    private static void _ValidateOptions(Action<TwilioSmsOptions> configure)
    {
        using var provider = _BuildProvider(setup =>
            setup.UseTwilio(options =>
            {
                options.Sid = _ValidSid;
                options.AuthToken = "token";
                options.From = "MyApp";
                configure(options);
            })
        );

        _ = provider.GetRequiredService<IOptions<TwilioSmsOptions>>().Value;
    }

    private static ServiceProvider _BuildProvider(
        Action<HeadlessSmsSetupBuilder> configure,
        Action<IServiceCollection>? beforeSms = null,
        Action<IServiceCollection>? afterSms = null
    )
    {
        var services = new ServiceCollection();
        beforeSms?.Invoke(services);
        services.AddHeadlessSms(configure);
        afterSms?.Invoke(services);

        return services.BuildServiceProvider();
    }

    // Runs the named client's builder actions the way IHttpClientFactory does, without sending a request.
    private static HttpMessageHandler _BuildPrimaryHandler(
        ServiceProvider provider,
        out HttpClientFactoryOptions factoryOptions
    )
    {
        factoryOptions = provider
            .GetRequiredService<IOptionsMonitor<HttpClientFactoryOptions>>()
            .Get(SetupTwilio.HttpClientName);

        var builder = provider.GetRequiredService<HttpMessageHandlerBuilder>();
        builder.Name = SetupTwilio.HttpClientName;

        foreach (var action in factoryOptions.HttpMessageHandlerBuilderActions)
        {
            action(builder);
        }

        return builder.PrimaryHandler;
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
