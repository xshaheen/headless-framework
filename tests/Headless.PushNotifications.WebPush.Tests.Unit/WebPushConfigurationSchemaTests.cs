// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text.Json;
using Headless.PushNotifications;
using Headless.PushNotifications.WebPush;
using Headless.Testing.Tests;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Tests;

public sealed class WebPushConfigurationSchemaTests : TestBase
{
    [Fact]
    public async Task should_validate_web_push_schema_contents_defaults_enums_and_payloads()
    {
        WebPushOptions.SectionPath.Should().Be("Headless:PushNotifications:WebPush");

        var schemaJson = await ConfigurationSchemaTestHelper.ReadSchemaJsonAsync(
            "Headless.PushNotifications.WebPush",
            AbortToken
        );
        using var doc = JsonDocument.Parse(schemaJson);

        var section = ConfigurationSchemaTestHelper.GetSectionElement(doc, WebPushOptions.SectionPath);
        var props = section.GetProperty("properties");

        // Runtime-only IWebProxy must be omitted.
        props.TryGetProperty("Proxy", out _).Should().BeFalse();

        props.GetProperty("DefaultTimeToLive").GetProperty("default").GetString().Should().Be("1.00:00:00");
        props.GetProperty("DefaultUrgency").GetProperty("default").GetString().Should().Be("Normal");
        props.GetProperty("TokenLifetime").GetProperty("default").GetString().Should().Be("12:00:00");
        props.GetProperty("MaxConcurrency").GetProperty("default").GetInt32().Should().Be(100);
        ConfigurationSchemaTestHelper.AssertAllPropertiesHaveDescriptions(section);

        await ConfigurationSchemaTestHelper.AssertPayloadsAsync(
            schemaJson,
            validDefaultPayload: """
            {
              "Headless": {
                "PushNotifications": {
                  "WebPush": {
                    "Subject": "mailto:ops@example.com",
                    "PublicKey": "public-key",
                    "PrivateKey": "private-key",
                    "DefaultTimeToLive": "06:00:00",
                    "DefaultUrgency": "High",
                    "TokenLifetime": "01:00:00",
                    "MaxConcurrency": 50
                  }
                }
              }
            }
            """,
            validNamedPayload: """
            {
              "Headless": {
                "PushNotifications": {
                  "WebPush": {
                    "web": {
                      "Subject": "https://app.example.com",
                      "PublicKey": "public-key",
                      "PrivateKey": "private-key",
                      "DefaultUrgency": "Low"
                    }
                  }
                }
              }
            }
            """,
            unknownDefaultKeyPayload: """{ "Headless": { "PushNotifications": { "WebPush": { "Subjct": "mailto:ops@example.com" } } } }""",
            unknownNamedKeyPayload: """{ "Headless": { "PushNotifications": { "WebPush": { "web": { "Subjct": "https://app.example.com" } } } } }""",
            AbortToken,
            """{ "Headless": { "PushNotifications": { "WebPush": { "DefaultUrgency": "Critical" } } } }"""
        );
    }

    [Fact]
    public void should_bind_default_and_named_sections_via_parameterless_use_web_push_without_inheriting_defaults()
    {
        var defaultKeys = WebPushVapidKeyPair.Generate();
        var webKeys = WebPushVapidKeyPair.Generate();

        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Headless:PushNotifications:WebPush:Subject"] = "mailto:default@example.com",
                    ["Headless:PushNotifications:WebPush:PublicKey"] = defaultKeys.PublicKey,
                    ["Headless:PushNotifications:WebPush:PrivateKey"] = defaultKeys.PrivateKey,
                    ["Headless:PushNotifications:WebPush:DefaultUrgency"] = "High",
                    ["Headless:PushNotifications:WebPush:MaxConcurrency"] = "25",
                    ["Headless:PushNotifications:WebPush:web:Subject"] = "https://web.example.com",
                    ["Headless:PushNotifications:WebPush:web:PublicKey"] = webKeys.PublicKey,
                    ["Headless:PushNotifications:WebPush:web:PrivateKey"] = webKeys.PrivateKey,
                }
            )
            .Build();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddHeadlessPushNotifications(static setup =>
        {
            setup.UseWebPush();
            setup.AddNamed("web", static i => i.UseWebPush());
        });

        using var provider = services.BuildServiceProvider();
        var monitor = provider.GetRequiredService<IOptionsMonitor<WebPushOptions>>();

        var defaultOptions = monitor.CurrentValue;
        defaultOptions.Subject.Should().Be("mailto:default@example.com");
        defaultOptions.DefaultUrgency.Should().Be(WebPushUrgency.High);
        defaultOptions.MaxConcurrency.Should().Be(25);

        var webOptions = monitor.Get("web");
        webOptions.Subject.Should().Be("https://web.example.com");
        webOptions.DefaultUrgency.Should().Be(WebPushUrgency.Normal);
        webOptions.MaxConcurrency.Should().Be(100);

        provider.GetRequiredService<IPushNotificationService>().Should().BeOfType<WebPushNotificationService>();
        provider
            .GetRequiredKeyedService<IPushNotificationService>("web")
            .Should()
            .BeOfType<WebPushNotificationService>();
    }

    [Fact]
    public void should_report_configuration_key_when_parameterless_default_or_named_web_push_options_are_invalid()
    {
        var keys = WebPushVapidKeyPair.Generate();

        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Headless:PushNotifications:WebPush:PublicKey"] = keys.PublicKey,
                    ["Headless:PushNotifications:WebPush:PrivateKey"] = keys.PrivateKey,
                    ["Headless:PushNotifications:WebPush:web:PublicKey"] = keys.PublicKey,
                    ["Headless:PushNotifications:WebPush:web:PrivateKey"] = keys.PrivateKey,
                }
            )
            .Build();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddHeadlessPushNotifications(static setup =>
        {
            setup.UseWebPush();
            setup.AddNamed("web", static i => i.UseWebPush());
        });

        using var provider = services.BuildServiceProvider();
        var monitor = provider.GetRequiredService<IOptionsMonitor<WebPushOptions>>();

        var defaultAct = () => monitor.CurrentValue;
        defaultAct
            .Should()
            .Throw<OptionsValidationException>()
            .Which.Failures.Should()
            .Contain(static failure =>
                failure.Contains("Headless:PushNotifications:WebPush:Subject", StringComparison.Ordinal)
            );

        var namedAct = () => monitor.Get("web");
        namedAct
            .Should()
            .Throw<OptionsValidationException>()
            .Which.Failures.Should()
            .Contain(static failure =>
                failure.Contains("Headless:PushNotifications:WebPush:web:Subject", StringComparison.Ordinal)
            );
    }
}
