// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Security.Cryptography;
using System.Text.Json;
using Headless.PushNotifications;
using Headless.PushNotifications.Apns;
using Headless.Testing.Tests;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Tests;

public sealed class ApnsConfigurationSchemaTests : TestBase
{
    [Fact]
    public async Task should_validate_apns_schema_contents_defaults_enums_and_payloads()
    {
        ApnsOptions.SectionPath.Should().Be("Headless:PushNotifications:Apns");

        var schemaJson = await ConfigurationSchemaTestHelper.ReadSchemaJsonAsync(
            "Headless.PushNotifications.Apns",
            AbortToken
        );
        using var doc = JsonDocument.Parse(schemaJson);

        var section = ConfigurationSchemaTestHelper.GetSectionElement(doc, ApnsOptions.SectionPath);
        var props = section.GetProperty("properties");

        // Runtime-only IWebProxy must be omitted.
        props.TryGetProperty("Proxy", out _).Should().BeFalse();

        props.GetProperty("Environment").GetProperty("default").GetString().Should().Be("Production");
        props.GetProperty("PushType").GetProperty("default").GetString().Should().Be("Alert");
        props.GetProperty("Priority").GetProperty("default").GetString().Should().Be("Immediate");
        props.GetProperty("MaxConcurrency").GetProperty("default").GetInt32().Should().Be(100);
        props.GetProperty("MaxConnections").GetProperty("default").GetInt32().Should().Be(4);
        ConfigurationSchemaTestHelper.AssertAllPropertiesHaveDescriptions(section);

        await ConfigurationSchemaTestHelper.AssertPayloadsAsync(
            schemaJson,
            validDefaultPayload: """
            {
              "Headless": {
                "PushNotifications": {
                  "Apns": {
                    "KeyId": "ABC123DEFG",
                    "TeamId": "DEF123GHIJ",
                    "PrivateKey": "pem-placeholder",
                    "BundleId": "com.example.app",
                    "Environment": "Sandbox",
                    "PushType": "Alert",
                    "Priority": "Immediate",
                    "MaxConcurrency": 50,
                    "MaxConnections": 2
                  }
                }
              }
            }
            """,
            validNamedPayload: """
            {
              "Headless": {
                "PushNotifications": {
                  "Apns": {
                    "voip": {
                      "KeyId": "ABC123DEFG",
                      "TeamId": "DEF123GHIJ",
                      "PrivateKey": "pem-placeholder",
                      "BundleId": "com.example.app",
                      "PushType": "Voip",
                      "Priority": "PowerConsiderate"
                    }
                  }
                }
              }
            }
            """,
            unknownDefaultKeyPayload: """{ "Headless": { "PushNotifications": { "Apns": { "BundlId": "com.example.app" } } } }""",
            unknownNamedKeyPayload: """{ "Headless": { "PushNotifications": { "Apns": { "voip": { "BundlId": "com.example.app" } } } } }""",
            AbortToken,
            """{ "Headless": { "PushNotifications": { "Apns": { "Environment": "Staging" } } } }""",
            """{ "Headless": { "PushNotifications": { "Apns": { "PushType": "Invalid" } } } }""",
            """{ "Headless": { "PushNotifications": { "Apns": { "Priority": "Urgent" } } } }"""
        );
    }

    [Fact]
    public void should_bind_default_and_named_sections_via_parameterless_use_apns_without_inheriting_defaults()
    {
        using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var privateKeyPem = ecdsa.ExportPkcs8PrivateKeyPem();

        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Headless:PushNotifications:Apns:KeyId"] = "ABC123DEFG",
                    ["Headless:PushNotifications:Apns:TeamId"] = "DEF123GHIJ",
                    ["Headless:PushNotifications:Apns:PrivateKey"] = privateKeyPem,
                    ["Headless:PushNotifications:Apns:BundleId"] = "com.example.default",
                    ["Headless:PushNotifications:Apns:Environment"] = "Sandbox",
                    ["Headless:PushNotifications:Apns:MaxConcurrency"] = "25",
                    ["Headless:PushNotifications:Apns:voip:KeyId"] = "XYZ987WXYZ",
                    ["Headless:PushNotifications:Apns:voip:TeamId"] = "DEF123GHIJ",
                    ["Headless:PushNotifications:Apns:voip:PrivateKey"] = privateKeyPem,
                    ["Headless:PushNotifications:Apns:voip:BundleId"] = "com.example.voip",
                    ["Headless:PushNotifications:Apns:voip:PushType"] = "Voip",
                }
            )
            .Build();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddHeadlessPushNotifications(static setup =>
        {
            setup.UseApns();
            setup.AddNamed("voip", static i => i.UseApns());
        });

        using var provider = services.BuildServiceProvider();
        var monitor = provider.GetRequiredService<IOptionsMonitor<ApnsOptions>>();

        var defaultOptions = monitor.CurrentValue;
        defaultOptions.BundleId.Should().Be("com.example.default");
        defaultOptions.Environment.Should().Be(ApnsEnvironment.Sandbox);
        defaultOptions.MaxConcurrency.Should().Be(25);

        var voipOptions = monitor.Get("voip");
        voipOptions.BundleId.Should().Be("com.example.voip");
        voipOptions.PushType.Should().Be(ApnsPushType.Voip);
        voipOptions.Environment.Should().Be(ApnsEnvironment.Production);
        voipOptions.MaxConcurrency.Should().Be(100);

        provider.GetRequiredService<IPushNotificationService>().Should().BeOfType<ApnsPushNotificationService>();
        provider
            .GetRequiredKeyedService<IPushNotificationService>("voip")
            .Should()
            .BeOfType<ApnsPushNotificationService>();
    }

    [Fact]
    public void should_report_configuration_key_when_parameterless_default_or_named_apns_options_are_invalid()
    {
        using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var privateKeyPem = ecdsa.ExportPkcs8PrivateKeyPem();

        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Headless:PushNotifications:Apns:KeyId"] = "ABC123DEFG",
                    ["Headless:PushNotifications:Apns:TeamId"] = "DEF123GHIJ",
                    ["Headless:PushNotifications:Apns:PrivateKey"] = privateKeyPem,
                    ["Headless:PushNotifications:Apns:voip:KeyId"] = "ABC123DEFG",
                    ["Headless:PushNotifications:Apns:voip:TeamId"] = "DEF123GHIJ",
                    ["Headless:PushNotifications:Apns:voip:PrivateKey"] = privateKeyPem,
                }
            )
            .Build();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddHeadlessPushNotifications(static setup =>
        {
            setup.UseApns();
            setup.AddNamed("voip", static i => i.UseApns());
        });

        using var provider = services.BuildServiceProvider();
        var monitor = provider.GetRequiredService<IOptionsMonitor<ApnsOptions>>();

        var defaultAct = () => monitor.CurrentValue;
        defaultAct
            .Should()
            .Throw<OptionsValidationException>()
            .Which.Failures.Should()
            .Contain(static failure =>
                failure.Contains("Headless:PushNotifications:Apns:BundleId", StringComparison.Ordinal)
            );

        var namedAct = () => monitor.Get("voip");
        namedAct
            .Should()
            .Throw<OptionsValidationException>()
            .Which.Failures.Should()
            .Contain(static failure =>
                failure.Contains("Headless:PushNotifications:Apns:voip:BundleId", StringComparison.Ordinal)
            );
    }
}
