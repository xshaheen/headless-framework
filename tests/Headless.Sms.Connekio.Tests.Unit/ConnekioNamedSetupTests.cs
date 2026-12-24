// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Sms;
using Headless.Sms.Connekio;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http;
using Microsoft.Extensions.Options;

namespace Tests;

public sealed class ConnekioNamedSetupTests
{
    private static IConfiguration _Config(string sender)
    {
        return new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["SingleSmsEndpoint"] = "https://example.test/sms/single",
                    ["BatchSmsEndpoint"] = "https://example.test/sms/batch",
                    ["Sender"] = sender,
                    ["AccountId"] = "account",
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
            setup.UseConnekio(_Config("DEFAULT-SENDER"));
            setup.AddNamed("otp", static i => i.UseConnekio(_Config("OTP-SENDER")));
            setup.AddNamed("marketing", static i => i.UseConnekio(_Config("MKT-SENDER")));
        });

        var monitor = provider.GetRequiredService<IOptionsMonitor<ConnekioSmsOptions>>();
        monitor.Get("otp").Sender.Should().Be("OTP-SENDER");
        monitor.Get("marketing").Sender.Should().Be("MKT-SENDER");

        var senderProvider = provider.GetRequiredService<ISmsSenderProvider>();
        senderProvider.GetSender("otp").Should().NotBeSameAs(senderProvider.GetSender("marketing"));

        var httpOptions = provider.GetRequiredService<IOptionsMonitor<HttpClientFactoryOptions>>();
        httpOptions.Get("Headless:ConnekioSms:otp").HttpMessageHandlerBuilderActions.Should().NotBeEmpty();
        httpOptions.Get("Headless:ConnekioSms:marketing").HttpMessageHandlerBuilderActions.Should().NotBeEmpty();
        httpOptions.Get("Headless:ConnekioSms:unregistered").HttpMessageHandlerBuilderActions.Should().BeEmpty();
    }

    [Fact]
    public void should_isolate_default_and_named_sender_with_keyed_bulk_forward()
    {
        using var provider = _BuildProvider(static setup =>
        {
            setup.UseConnekio(_Config("DEFAULT-SENDER"));
            setup.AddNamed("otp", static i => i.UseConnekio(_Config("OTP-SENDER")));
        });

        var monitor = provider.GetRequiredService<IOptionsMonitor<ConnekioSmsOptions>>();
        monitor.CurrentValue.Sender.Should().Be("DEFAULT-SENDER");
        monitor.Get("otp").Sender.Should().Be("OTP-SENDER");

        var defaultSender = provider.GetRequiredService<ISmsSender>();
        defaultSender.Should().BeOfType<ConnekioSmsSender>();

        var named = provider.GetRequiredService<ISmsSenderProvider>().GetSender("otp");
        named.Should().BeOfType<ConnekioSmsSender>();
        named.Should().NotBeSameAs(defaultSender);
        named.Should().BeAssignableTo<IBulkSmsSender>();
        provider.GetRequiredKeyedService<ISmsSender>("otp").Should().BeSameAs(named);
        provider.GetRequiredKeyedService<IBulkSmsSender>("otp").Should().BeSameAs(named);
    }
}
