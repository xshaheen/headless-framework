// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.PushNotifications;
using Headless.PushNotifications.WebPush;
using Headless.Testing.Tests;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Tests;

public sealed class WebPushSetupTests : TestBase
{
    [Fact]
    public void should_register_default_service_across_all_overloads()
    {
        var keys = WebPushTestRig.CreateVapidKeyPair();

        // Action<WebPushOptions>
        {
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddHeadlessPushNotifications(setup =>
                setup.UseWebPush(o =>
                {
                    o.Subject = "mailto:ops@example.com";
                    o.PublicKey = keys.PublicKey;
                    o.PrivateKey = keys.PrivateKey;
                })
            );
            using var provider = services.BuildServiceProvider();
            provider.GetRequiredService<IPushNotificationService>().Should().NotBeNull();
        }

        // Action<WebPushOptions, IServiceProvider>
        {
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddHeadlessPushNotifications(setup =>
                setup.UseWebPush(
                    (o, _) =>
                    {
                        o.Subject = "https://app.example.com";
                        o.PublicKey = keys.PublicKey;
                        o.PrivateKey = keys.PrivateKey;
                    }
                )
            );
            using var provider = services.BuildServiceProvider();
            provider.GetRequiredService<IPushNotificationService>().Should().NotBeNull();
        }

        // IConfiguration
        {
            var config = new ConfigurationBuilder()
                .AddInMemoryCollection(
                    new Dictionary<string, string?>(StringComparer.Ordinal)
                    {
                        ["WebPush:Subject"] = "mailto:ops@example.com",
                        ["WebPush:PublicKey"] = keys.PublicKey,
                        ["WebPush:PrivateKey"] = keys.PrivateKey,
                        ["WebPush:DefaultTimeToLive"] = "00:30:00",
                    }
                )
                .Build();

            var services = new ServiceCollection();
            services.AddLogging();
            services.AddHeadlessPushNotifications(setup => setup.UseWebPush(config.GetSection("WebPush")));
            using var provider = services.BuildServiceProvider();
            provider.GetRequiredService<IPushNotificationService>().Should().NotBeNull();
            provider
                .GetRequiredService<IOptionsMonitor<WebPushOptions>>()
                .CurrentValue.DefaultTimeToLive.Should()
                .Be(TimeSpan.FromMinutes(30));
        }

        // Pre-built WebPushOptions
        {
            var prebuilt = new WebPushOptions
            {
                Subject = "mailto:ops@example.com",
                PublicKey = keys.PublicKey,
                PrivateKey = keys.PrivateKey,
                DefaultUrgency = WebPushUrgency.High,
            };

            var services = new ServiceCollection();
            services.AddLogging();
            services.AddHeadlessPushNotifications(setup => setup.UseWebPush(prebuilt));
            using var provider = services.BuildServiceProvider();
            provider.GetRequiredService<IPushNotificationService>().Should().NotBeNull();
            provider
                .GetRequiredService<IOptionsMonitor<WebPushOptions>>()
                .CurrentValue.DefaultUrgency.Should()
                .Be(WebPushUrgency.High);
        }
    }

    [Fact]
    public void should_isolate_named_web_push_instances_and_options()
    {
        var keysA = WebPushTestRig.CreateVapidKeyPair();
        var keysB = WebPushTestRig.CreateVapidKeyPair();
        var configB = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Subject"] = "https://b.example.com",
                    ["PublicKey"] = keysB.PublicKey,
                    ["PrivateKey"] = keysB.PrivateKey,
                }
            )
            .Build();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHeadlessPushNotifications(setup =>
        {
            setup.AddNamed("web-a", i =>
                i.UseWebPush(o =>
                {
                    o.Subject = "mailto:a@example.com";
                    o.PublicKey = keysA.PublicKey;
                    o.PrivateKey = keysA.PrivateKey;
                })
            );
            setup.AddNamed("web-b", i => i.UseWebPush(configB));
            setup.AddNamed("web-c", i =>
                i.UseWebPush(
                    (o, _) =>
                    {
                        o.Subject = "mailto:c@example.com";
                        o.PublicKey = keysA.PublicKey;
                        o.PrivateKey = keysA.PrivateKey;
                    }
                )
            );
            setup.AddNamed("web-d", i =>
                i.UseWebPush(
                    new WebPushOptions
                    {
                        Subject = "mailto:d@example.com",
                        PublicKey = keysB.PublicKey,
                        PrivateKey = keysB.PrivateKey,
                    }
                )
            );
        });

        using var provider = services.BuildServiceProvider();
        var serviceProvider = provider.GetRequiredService<IPushNotificationServiceProvider>();
        var optionsMonitor = provider.GetRequiredService<IOptionsMonitor<WebPushOptions>>();

        provider.GetService<IPushNotificationService>().Should().BeNull();
        serviceProvider.GetService("web-a").Should().NotBeSameAs(serviceProvider.GetService("web-b"));
        optionsMonitor.Get("web-a").Subject.Should().Be("mailto:a@example.com");
        optionsMonitor.Get("web-b").Subject.Should().Be("https://b.example.com");
        optionsMonitor.Get("web-c").Subject.Should().Be("mailto:c@example.com");
        optionsMonitor.Get("web-d").Subject.Should().Be("mailto:d@example.com");
    }

    [Fact]
    public void should_fail_options_validation_when_vapid_keys_are_invalid()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHeadlessPushNotifications(setup =>
            setup.UseWebPush(o =>
            {
                o.Subject = "http://not-https.example.com";
                o.PublicKey = "invalid";
                o.PrivateKey = "invalid";
            })
        );

        using var provider = services.BuildServiceProvider();
        var act = () => provider.GetRequiredService<IOptionsMonitor<WebPushOptions>>().CurrentValue;

        act.Should().Throw<OptionsValidationException>();
    }
}
