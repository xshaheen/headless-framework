// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Sms;
using Headless.Sms.Twilio;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http;
using Microsoft.Extensions.Options;
using Twilio.Clients;

namespace Tests;

public sealed class TwilioNamedSetupTests
{
    private static IConfiguration _Config(string sid)
    {
        return new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Sid"] = sid,
                    ["AuthToken"] = "token",
                    ["From"] = "+15551234567",
                }
            )
            .Build();
    }

    private static ServiceProvider _BuildProvider(Action<HeadlessSmsSetupBuilder> configure)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHeadlessSms(configure);

        return services.BuildServiceProvider();
    }

    [Fact]
    public void should_build_distinct_keyed_twilio_clients_from_their_own_named_options()
    {
        using var provider = _BuildProvider(static setup =>
        {
            setup.UseTwilio(_Config("AC0000000000000000000000000000001"));
            setup.AddNamed("otp", static i => i.UseTwilio(_Config("AC0000000000000000000000000000002")));
            setup.AddNamed("marketing", static i => i.UseTwilio(_Config("AC0000000000000000000000000000003")));
        });

        var otpClient = provider.GetRequiredKeyedService<ITwilioRestClient>("otp");
        var marketingClient = provider.GetRequiredKeyedService<ITwilioRestClient>("marketing");
        otpClient.Should().NotBeSameAs(marketingClient);
        otpClient.AccountSid.Should().Be("AC0000000000000000000000000000002");
        marketingClient.AccountSid.Should().Be("AC0000000000000000000000000000003");
        provider.GetRequiredService<ITwilioRestClient>().AccountSid.Should().Be("AC0000000000000000000000000000001");

        var httpOptions = provider.GetRequiredService<IOptionsMonitor<HttpClientFactoryOptions>>();
        var otpHttpOptions = httpOptions.Get("Headless:TwilioSms:otp");
        otpHttpOptions.HttpMessageHandlerBuilderActions.Should().NotBeEmpty();
        otpHttpOptions.HandlerLifetime.Should().Be(Timeout.InfiniteTimeSpan);
        httpOptions.Get("Headless:TwilioSms:marketing").HttpMessageHandlerBuilderActions.Should().NotBeEmpty();
        httpOptions.Get("Headless:TwilioSms:marketing").HandlerLifetime.Should().Be(Timeout.InfiniteTimeSpan);
        httpOptions.Get("Headless:TwilioSms:unregistered").HttpMessageHandlerBuilderActions.Should().BeEmpty();

        var builder = provider.GetRequiredService<HttpMessageHandlerBuilder>();
        builder.Name = "Headless:TwilioSms:otp";
        foreach (var action in otpHttpOptions.HttpMessageHandlerBuilderActions)
        {
            action(builder);
        }

        using var primaryHandler = builder.PrimaryHandler;
        var sockets = primaryHandler.Should().BeOfType<SocketsHttpHandler>().Subject;
        sockets.PooledConnectionLifetime.Should().Be(TimeSpan.FromMinutes(2));
        sockets.AllowAutoRedirect.Should().BeFalse();
    }

    [Fact]
    public void should_resolve_named_sender_without_bulk_and_leave_default_unaffected()
    {
        using var provider = _BuildProvider(static setup =>
        {
            setup.UseTwilio(_Config("AC0000000000000000000000000000001"));
            setup.AddNamed("otp", static i => i.UseTwilio(_Config("AC0000000000000000000000000000002")));
        });

        var monitor = provider.GetRequiredService<IOptionsMonitor<TwilioSmsOptions>>();
        monitor.CurrentValue.Sid.Should().Be("AC0000000000000000000000000000001");
        monitor.Get("otp").Sid.Should().Be("AC0000000000000000000000000000002");

        var named = provider.GetRequiredService<ISmsSenderProvider>().GetSender("otp");
        named.Should().BeOfType<TwilioSmsSender>();
        named.Should().NotBeAssignableTo<IBulkSmsSender>();
        provider.GetRequiredKeyedService<ISmsSender>("otp").Should().BeSameAs(named);
        provider.GetRequiredService<ISmsSender>().Should().NotBeSameAs(named);
        provider.GetKeyedService<IBulkSmsSender>("otp").Should().BeNull();
    }
}
