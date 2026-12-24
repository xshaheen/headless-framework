// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Sms;
using Headless.Sms.Infobip;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http;
using Microsoft.Extensions.Options;

namespace Tests;

public sealed class InfobipNamedSetupTests
{
    private static IConfiguration _Config(string sender)
    {
        return new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Sender"] = sender,
                    ["ApiKey"] = "api-key",
                    ["BasePath"] = "https://example.test",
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
    public void should_isolate_options_and_http_clients_across_named_instances()
    {
        using var provider = _BuildProvider(static setup =>
        {
            setup.UseInfobip(_Config("DEFAULT-SENDER"));
            setup.AddNamed("otp", static i => i.UseInfobip(_Config("OTP-SENDER")));
            setup.AddNamed("marketing", static i => i.UseInfobip(_Config("MKT-SENDER")));
        });

        var monitor = provider.GetRequiredService<IOptionsMonitor<InfobipSmsOptions>>();
        monitor.Get("otp").Sender.Should().Be("OTP-SENDER");
        monitor.Get("marketing").Sender.Should().Be("MKT-SENDER");

        var senderProvider = provider.GetRequiredService<ISmsSenderProvider>();
        senderProvider.GetSender("otp").Should().NotBeSameAs(senderProvider.GetSender("marketing"));

        var httpOptions = provider.GetRequiredService<IOptionsMonitor<HttpClientFactoryOptions>>();
        httpOptions.Get("Headless:InfobipSms:otp").HttpMessageHandlerBuilderActions.Should().NotBeEmpty();
        httpOptions.Get("Headless:InfobipSms:marketing").HttpMessageHandlerBuilderActions.Should().NotBeEmpty();
        httpOptions.Get("Headless:InfobipSms:unregistered").HttpMessageHandlerBuilderActions.Should().BeEmpty();
    }

    [Fact]
    public void should_isolate_default_and_named_sender_with_keyed_bulk_forward()
    {
        using var provider = _BuildProvider(static setup =>
        {
            setup.UseInfobip(_Config("DEFAULT-SENDER"));
            setup.AddNamed("otp", static i => i.UseInfobip(_Config("OTP-SENDER")));
        });

        var monitor = provider.GetRequiredService<IOptionsMonitor<InfobipSmsOptions>>();
        monitor.CurrentValue.Sender.Should().Be("DEFAULT-SENDER");
        monitor.Get("otp").Sender.Should().Be("OTP-SENDER");

        var defaultSender = provider.GetRequiredService<ISmsSender>();
        defaultSender.Should().BeOfType<InfobipSmsSender>();

        var named = provider.GetRequiredService<ISmsSenderProvider>().GetSender("otp");
        named.Should().BeOfType<InfobipSmsSender>();
        named.Should().NotBeSameAs(defaultSender);
        named.Should().BeAssignableTo<IBulkSmsSender>();
        provider.GetRequiredKeyedService<ISmsSender>("otp").Should().BeSameAs(named);
        provider.GetRequiredKeyedService<IBulkSmsSender>("otp").Should().BeSameAs(named);
    }
}
