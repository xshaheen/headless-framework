// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Sms;
using Headless.Sms.Cequens;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http;
using Microsoft.Extensions.Options;

namespace Tests;

public sealed class CequensNamedSetupTests
{
    private static IConfiguration _Config(string senderName)
    {
        return new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["SingleSmsEndpoint"] = "https://example.test/sms",
                    ["TokenEndpoint"] = "https://example.test/auth",
                    ["ApiKey"] = "api-key",
                    ["UserName"] = "user",
                    ["SenderName"] = senderName,
                }
            )
            .Build();
    }

    private static ServiceProvider _BuildProvider(
        Action<HeadlessSmsSetupBuilder> configure,
        bool withTimeProvider = true
    )
    {
        var services = new ServiceCollection();
        services.AddLogging();
        if (withTimeProvider)
        {
            services.AddSingleton(TimeProvider.System);
        }

        services.AddHeadlessSms(configure);

        return services.BuildServiceProvider();
    }

    [Fact]
    public void should_resolve_named_sender_when_host_registers_no_time_provider()
    {
        using var provider = _BuildProvider(
            static setup => setup.AddNamed("otp", static i => i.UseCequens(_Config("OTP"))),
            withTimeProvider: false
        );

        provider.GetRequiredKeyedService<ISmsSender>("otp").Should().BeOfType<CequensSmsSender>();
    }

    [Fact]
    public void should_isolate_options_and_http_clients_across_named_instances()
    {
        using var provider = _BuildProvider(static setup =>
        {
            setup.UseCequens(_Config("DEFAULT-SENDER"));
            setup.AddNamed("otp", static i => i.UseCequens(_Config("OTP-SENDER")));
            setup.AddNamed("marketing", static i => i.UseCequens(_Config("MKT-SENDER")));
        });

        var monitor = provider.GetRequiredService<IOptionsMonitor<CequensSmsOptions>>();
        monitor.Get("otp").SenderName.Should().Be("OTP-SENDER");
        monitor.Get("marketing").SenderName.Should().Be("MKT-SENDER");

        var senderProvider = provider.GetRequiredService<ISmsSenderProvider>();
        senderProvider.GetSender("otp").Should().NotBeSameAs(senderProvider.GetSender("marketing"));

        var httpOptions = provider.GetRequiredService<IOptionsMonitor<HttpClientFactoryOptions>>();
        httpOptions.Get("Headless:CequensSms:otp").HttpMessageHandlerBuilderActions.Should().NotBeEmpty();
        httpOptions.Get("Headless:CequensSms:marketing").HttpMessageHandlerBuilderActions.Should().NotBeEmpty();
        httpOptions.Get("Headless:CequensSms:unregistered").HttpMessageHandlerBuilderActions.Should().BeEmpty();
    }

    [Fact]
    public void should_isolate_default_and_named_sender_with_keyed_bulk_forward()
    {
        using var provider = _BuildProvider(static setup =>
        {
            setup.UseCequens(_Config("DEFAULT-SENDER"));
            setup.AddNamed("otp", static i => i.UseCequens(_Config("OTP-SENDER")));
        });

        var monitor = provider.GetRequiredService<IOptionsMonitor<CequensSmsOptions>>();
        monitor.CurrentValue.SenderName.Should().Be("DEFAULT-SENDER");
        monitor.Get("otp").SenderName.Should().Be("OTP-SENDER");

        var defaultSender = provider.GetRequiredService<ISmsSender>();
        defaultSender.Should().BeOfType<CequensSmsSender>();

        var named = provider.GetRequiredService<ISmsSenderProvider>().GetSender("otp");
        named.Should().BeOfType<CequensSmsSender>();
        named.Should().NotBeSameAs(defaultSender);
        named.Should().BeAssignableTo<IBulkSmsSender>();
        provider.GetRequiredKeyedService<ISmsSender>("otp").Should().BeSameAs(named);
        provider.GetRequiredKeyedService<IBulkSmsSender>("otp").Should().BeSameAs(named);
    }

    [Fact]
    public void should_dispose_each_named_sender_independently_when_container()
    {
        var provider = _BuildProvider(static setup =>
        {
            setup.UseCequens(_Config("DEFAULT-SENDER"));
            setup.AddNamed("otp", static i => i.UseCequens(_Config("OTP-SENDER")));
            setup.AddNamed("marketing", static i => i.UseCequens(_Config("MKT-SENDER")));
        });
        var first = provider.GetRequiredKeyedService<ISmsSender>("otp");
        var second = provider.GetRequiredKeyedService<ISmsSender>("marketing");
        first.Should().NotBeSameAs(second);

        var dispose = () => provider.Dispose();
        dispose.Should().NotThrow();
        dispose.Should().NotThrow();
    }
}
