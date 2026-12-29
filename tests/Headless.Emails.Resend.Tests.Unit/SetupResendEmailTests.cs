// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Emails;
using Headless.Emails.Resend;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Tests;

public sealed class SetupResendEmailTests
{
    [Fact]
    public void should_register_default_sender_and_batch_sender_as_same_singleton_via_delegate()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHeadlessEmails(static setup => setup.UseResend(static o => o.ApiKey = "fake-default-key"));

        using var provider = services.BuildServiceProvider();

        var sender = provider.GetRequiredService<IEmailSender>();
        var batchSender = provider.GetRequiredService<IBatchEmailSender>();

        sender.Should().BeOfType<ResendEmailSender>();
        batchSender.Should().BeSameAs(sender);
    }

    [Fact]
    public void should_register_default_sender_via_configuration_and_service_provider_delegate()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["ApiKey"] = "fake-config-key",
                    ["BaseUrl"] = "https://custom.resend.example",
                }
            )
            .Build();

        var services1 = new ServiceCollection();
        services1.AddLogging();
        services1.AddHeadlessEmails(setup => setup.UseResend(config));
        using var provider1 = services1.BuildServiceProvider();
        provider1
            .GetRequiredService<IOptionsMonitor<ResendEmailOptions>>()
            .CurrentValue.ApiKey.Should()
            .Be("fake-config-key");
        provider1
            .GetRequiredService<IOptionsMonitor<ResendEmailOptions>>()
            .CurrentValue.BaseUrl.Should()
            .Be("https://custom.resend.example");

        var services2 = new ServiceCollection();
        services2.AddLogging();
        services2.AddHeadlessEmails(static setup => setup.UseResend(static (o, _) => o.ApiKey = "fake-sp-key"));
        using var provider2 = services2.BuildServiceProvider();
        provider2
            .GetRequiredService<IOptionsMonitor<ResendEmailOptions>>()
            .CurrentValue.ApiKey.Should()
            .Be("fake-sp-key");
    }

    [Fact]
    public void should_register_named_resend_instances_with_isolated_options_and_keyed_batch_sender()
    {
        var marketingConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal) { ["ApiKey"] = "fake-marketing-key" }
            )
            .Build();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHeadlessEmails(setup =>
        {
            setup.UseResend(static o => o.ApiKey = "fake-default-key");
            setup.AddNamed("marketing", i => i.UseResend(marketingConfig));
            setup.AddNamed("alerts", static i => i.UseResend(static o => o.ApiKey = "fake-alerts-key"));
            setup.AddNamed("billing", static i => i.UseResend(static (o, _) => o.ApiKey = "fake-billing-key"));
        });

        using var provider = services.BuildServiceProvider();
        var monitor = provider.GetRequiredService<IOptionsMonitor<ResendEmailOptions>>();
        var senderProvider = provider.GetRequiredService<IEmailSenderProvider>();

        monitor.CurrentValue.ApiKey.Should().Be("fake-default-key");
        monitor.Get("marketing").ApiKey.Should().Be("fake-marketing-key");
        monitor.Get("alerts").ApiKey.Should().Be("fake-alerts-key");
        monitor.Get("billing").ApiKey.Should().Be("fake-billing-key");

        var marketingSender = senderProvider.GetSender("marketing");
        marketingSender.Should().BeOfType<ResendEmailSender>();
        provider.GetRequiredKeyedService<IBatchEmailSender>("marketing").Should().BeSameAs(marketingSender);
        provider
            .GetRequiredKeyedService<IBatchEmailSender>("alerts")
            .Should()
            .BeSameAs(senderProvider.GetSender("alerts"));
    }

    [Fact]
    public void should_throw_on_null_arguments_to_use_resend()
    {
        var services = new ServiceCollection();

        var act1 = () => services.AddHeadlessEmails(static setup => setup.UseResend((IConfiguration)null!));
        var act2 = () => services.AddHeadlessEmails(static setup => setup.UseResend((Action<ResendEmailOptions>)null!));
        var act3 = () =>
            services.AddHeadlessEmails(static setup =>
                setup.UseResend((Action<ResendEmailOptions, IServiceProvider>)null!)
            );

        act1.Should().Throw<ArgumentNullException>();
        act2.Should().Throw<ArgumentNullException>();
        act3.Should().Throw<ArgumentNullException>();
    }

    [Fact]
    public void should_disable_auto_redirect_on_resend_http_client_primary_handler()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHeadlessEmails(setup => setup.UseResend(o => o.ApiKey = "re_test_key"));

        using var provider = services.BuildServiceProvider();
        var factoryOptions = provider
            .GetRequiredService<IOptionsMonitor<Microsoft.Extensions.Http.HttpClientFactoryOptions>>()
            .Get(SetupResend.HttpClientName);

        using var socketsHandler = new SocketsHttpHandler { AllowAutoRedirect = true };
        var builder = new TestHttpMessageHandlerBuilder(provider, socketsHandler);
        foreach (var action in factoryOptions.HttpMessageHandlerBuilderActions)
        {
            action(builder);
        }

        socketsHandler.AllowAutoRedirect.Should().BeFalse();

        using var clientHandler = new HttpClientHandler { AllowAutoRedirect = true };
        var clientBuilder = new TestHttpMessageHandlerBuilder(provider, clientHandler);
        foreach (var action in factoryOptions.HttpMessageHandlerBuilderActions)
        {
            action(clientBuilder);
        }

        clientHandler.AllowAutoRedirect.Should().BeFalse();
    }

    private sealed class TestHttpMessageHandlerBuilder(IServiceProvider services, HttpMessageHandler primaryHandler)
        : Microsoft.Extensions.Http.HttpMessageHandlerBuilder
    {
        public override string? Name { get; set; } = SetupResend.HttpClientName;

        public override HttpMessageHandler PrimaryHandler { get; set; } = primaryHandler;

        public override IList<DelegatingHandler> AdditionalHandlers { get; } = [];

        public override IServiceProvider Services => services;

        public override HttpMessageHandler Build() => PrimaryHandler;
    }
}
