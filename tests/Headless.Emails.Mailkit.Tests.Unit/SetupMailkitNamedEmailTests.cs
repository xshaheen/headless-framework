// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Emails;
using Headless.Emails.Dev;
using Headless.Emails.Mailkit;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.ObjectPool;
using Microsoft.Extensions.Options;
using SmtpClient = MailKit.Net.Smtp.SmtpClient;

namespace Tests;

public sealed class SetupMailkitNamedEmailTests
{
    private static IConfiguration _SmtpConfig(
        string server,
        int port,
        string timeout = "00:00:30",
        int maxPoolSize = 10
    )
    {
        return new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Server"] = server,
                    ["Port"] = port.ToString(CultureInfo.InvariantCulture),
                    ["Timeout"] = timeout,
                    ["MaxPoolSize"] = maxPoolSize.ToString(CultureInfo.InvariantCulture),
                }
            )
            .Build();
    }

    private static ServiceProvider _BuildProvider(Action<HeadlessEmailsSetupBuilder> configure)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHeadlessEmails(configure);

        return services.BuildServiceProvider();
    }

    [Fact]
    public void should_isolate_options_and_pools_across_named_instances()
    {
        using var provider = _BuildProvider(static setup =>
        {
            setup.UseNoop();
            setup.AddNamed("smtp1", static i => i.UseMailkit(_SmtpConfig("h1", 25, "00:00:10", 3)));
            setup.AddNamed("smtp2", static i => i.UseMailkit(_SmtpConfig("h2", 587, "00:00:20", 7)));
        });

        var monitor = provider.GetRequiredService<IOptionsMonitor<MailkitSmtpOptions>>();
        monitor.Get("smtp1").Server.Should().Be("h1");
        monitor.Get("smtp1").Port.Should().Be(25);
        monitor.Get("smtp1").MaxPoolSize.Should().Be(3);
        monitor.Get("smtp2").Server.Should().Be("h2");
        monitor.Get("smtp2").Port.Should().Be(587);
        monitor.Get("smtp2").MaxPoolSize.Should().Be(7);

        var pool1 = provider.GetRequiredKeyedService<ObjectPool<SmtpClient>>("smtp1");
        var pool2 = provider.GetRequiredKeyedService<ObjectPool<SmtpClient>>("smtp2");
        pool1.Should().NotBeSameAs(pool2);

        var client1 = pool1.Get();
        var client2 = pool2.Get();
        try
        {
            client1.Timeout.Should().Be(10_000);
            client2.Timeout.Should().Be(20_000);
        }
        finally
        {
            pool1.Return(client1);
            pool2.Return(client2);
        }
    }

    [Theory]
    [InlineData("action")]
    [InlineData("config")]
    public void should_resolve_named_mailkit_sender_alongside_default_noop(string mode)
    {
        using var provider = _BuildProvider(setup =>
        {
            setup.UseNoop();
            setup.AddNamed("smtp", instance =>
            {
                if (string.Equals(mode, "action", StringComparison.Ordinal))
                {
                    instance.UseMailkit(static o =>
                    {
                        o.Server = "smtp.example.com";
                        o.Port = 2525;
                    });
                }
                else
                {
                    instance.UseMailkit(_SmtpConfig("smtp.example.com", 2525));
                }
            });
        });

        provider.GetRequiredService<IEmailSender>().Should().BeOfType<NoopEmailSender>();
        provider.GetRequiredKeyedService<IEmailSender>("smtp").Should().BeOfType<MailkitEmailSender>();
        provider.GetRequiredService<IEmailSenderProvider>().GetSender("smtp").Should().BeOfType<MailkitEmailSender>();

        var options = provider.GetRequiredService<IOptionsMonitor<MailkitSmtpOptions>>().Get("smtp");
        options.Server.Should().Be("smtp.example.com");
        options.Port.Should().Be(2525);
    }

    [Fact]
    public void should_keep_default_and_named_mailkit_settings_isolated()
    {
        using var provider = _BuildProvider(static setup =>
        {
            setup.UseMailkit(_SmtpConfig("hd", 1025));
            setup.AddNamed("relay", static i => i.UseMailkit(_SmtpConfig("hn", 2025)));
        });

        var monitor = provider.GetRequiredService<IOptionsMonitor<MailkitSmtpOptions>>();
        monitor.CurrentValue.Server.Should().Be("hd");
        monitor.Get("relay").Server.Should().Be("hn");

        provider.GetRequiredService<IEmailSender>().Should().BeOfType<MailkitEmailSender>();
        provider.GetRequiredKeyedService<IEmailSender>("relay").Should().BeOfType<MailkitEmailSender>();
    }

    [Fact]
    public void should_bind_default_and_named_sections_via_parameterless_use_mailkit_without_inheriting_defaults()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Headless:Emails:Mailkit:Server"] = "smtp.default.local",
                    ["Headless:Emails:Mailkit:Port"] = "2525",
                    ["Headless:Emails:Mailkit:MaxPoolSize"] = "20",
                    ["Headless:Emails:Mailkit:marketing:Server"] = "smtp.marketing.local",
                }
            )
            .Build();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddHeadlessEmails(static setup =>
        {
            setup.UseMailkit();
            setup.AddNamed("marketing", static i => i.UseMailkit());
        });

        using var provider = services.BuildServiceProvider();
        var monitor = provider.GetRequiredService<IOptionsMonitor<MailkitSmtpOptions>>();

        var defaultOptions = monitor.CurrentValue;
        defaultOptions.Server.Should().Be("smtp.default.local");
        defaultOptions.Port.Should().Be(2525);
        defaultOptions.MaxPoolSize.Should().Be(20);

        var marketingOptions = monitor.Get("marketing");
        marketingOptions.Server.Should().Be("smtp.marketing.local");
        marketingOptions.Port.Should().Be(587);
        marketingOptions.MaxPoolSize.Should().Be(10);

        provider.GetRequiredService<IEmailSender>().Should().BeOfType<MailkitEmailSender>();
        provider.GetRequiredKeyedService<IEmailSender>("marketing").Should().BeOfType<MailkitEmailSender>();
    }

    [Fact]
    public void should_report_configuration_key_when_parameterless_default_mailkit_options_are_invalid()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal) { ["Headless:Emails:Mailkit:Port"] = "587" }
            )
            .Build();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddHeadlessEmails(static setup => setup.UseMailkit());

        using var provider = services.BuildServiceProvider();
        var act = () => provider.GetRequiredService<IOptions<MailkitSmtpOptions>>().Value;

        act.Should()
            .Throw<OptionsValidationException>()
            .Which.Failures.Should()
            .Contain(static failure => failure.Contains("Headless:Emails:Mailkit:Server", StringComparison.Ordinal));
    }

    [Fact]
    public void should_report_configuration_key_when_parameterless_named_mailkit_options_are_invalid()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Headless:Emails:Mailkit:Server"] = "smtp.default.local",
                    ["Headless:Emails:Mailkit:marketing:Port"] = "2525",
                }
            )
            .Build();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddHeadlessEmails(static setup =>
        {
            setup.UseMailkit();
            setup.AddNamed("marketing", static i => i.UseMailkit());
        });

        using var provider = services.BuildServiceProvider();
        var act = () => provider.GetRequiredService<IOptionsMonitor<MailkitSmtpOptions>>().Get("marketing");

        act.Should()
            .Throw<OptionsValidationException>()
            .Which.Failures.Should()
            .Contain(static failure =>
                failure.Contains("Headless:Emails:Mailkit:marketing:Server", StringComparison.Ordinal)
            );
    }
}
