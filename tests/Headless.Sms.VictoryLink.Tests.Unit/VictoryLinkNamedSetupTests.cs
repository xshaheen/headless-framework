// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Sms;
using Headless.Sms.VictoryLink;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http;
using Microsoft.Extensions.Options;

namespace Tests;

public sealed class VictoryLinkNamedSetupTests
{
    private static IConfiguration _Config(string sender)
    {
        return new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Endpoint"] = "https://example.test/sms",
                    ["Sender"] = sender,
                    ["UserName"] = "user",
                    ["Password"] = "password",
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
            setup.UseVictoryLink(_Config("DEFAULT-SENDER"));
            setup.AddNamed("otp", static i => i.UseVictoryLink(_Config("OTP-SENDER")));
            setup.AddNamed("marketing", static i => i.UseVictoryLink(_Config("MKT-SENDER")));
        });

        var monitor = provider.GetRequiredService<IOptionsMonitor<VictoryLinkSmsOptions>>();
        monitor.Get("otp").Sender.Should().Be("OTP-SENDER");
        monitor.Get("marketing").Sender.Should().Be("MKT-SENDER");

        var senderProvider = provider.GetRequiredService<ISmsSenderProvider>();
        senderProvider.GetSender("otp").Should().NotBeSameAs(senderProvider.GetSender("marketing"));

        var httpOptions = provider.GetRequiredService<IOptionsMonitor<HttpClientFactoryOptions>>();
        httpOptions.Get("Headless:VictoryLinkSms:otp").HttpMessageHandlerBuilderActions.Should().NotBeEmpty();
        httpOptions.Get("Headless:VictoryLinkSms:marketing").HttpMessageHandlerBuilderActions.Should().NotBeEmpty();
        httpOptions.Get("Headless:VictoryLinkSms:unregistered").HttpMessageHandlerBuilderActions.Should().BeEmpty();
    }

    [Fact]
    public void should_isolate_default_and_named_sender_with_keyed_bulk_forward()
    {
        using var provider = _BuildProvider(static setup =>
        {
            setup.UseVictoryLink(_Config("DEFAULT-SENDER"));
            setup.AddNamed("otp", static i => i.UseVictoryLink(_Config("OTP-SENDER")));
        });

        var monitor = provider.GetRequiredService<IOptionsMonitor<VictoryLinkSmsOptions>>();
        monitor.CurrentValue.Sender.Should().Be("DEFAULT-SENDER");
        monitor.Get("otp").Sender.Should().Be("OTP-SENDER");

        var defaultSender = provider.GetRequiredService<ISmsSender>();
        defaultSender.Should().BeOfType<VictoryLinkSmsSender>();

        var named = provider.GetRequiredService<ISmsSenderProvider>().GetSender("otp");
        named.Should().BeOfType<VictoryLinkSmsSender>();
        named.Should().NotBeSameAs(defaultSender);
        named.Should().BeAssignableTo<IBulkSmsSender>();
        provider.GetRequiredKeyedService<ISmsSender>("otp").Should().BeSameAs(named);
        provider.GetRequiredKeyedService<IBulkSmsSender>("otp").Should().BeSameAs(named);
    }
}
