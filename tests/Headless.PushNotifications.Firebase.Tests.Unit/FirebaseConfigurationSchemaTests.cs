// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text.Json;
using Headless.PushNotifications;
using Headless.PushNotifications.Firebase;
using Headless.Testing.Tests;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Tests;

public sealed class FirebaseConfigurationSchemaTests : TestBase
{
    [Fact]
    public async Task should_validate_firebase_schema_contents_defaults_and_payloads()
    {
        FirebaseOptions.SectionPath.Should().Be("Headless:PushNotifications:Firebase");

        var schemaJson = await ConfigurationSchemaTestHelper.ReadSchemaJsonAsync(
            "Headless.PushNotifications.Firebase",
            AbortToken
        );
        using var doc = JsonDocument.Parse(schemaJson);

        var section = ConfigurationSchemaTestHelper.GetSectionElement(doc, FirebaseOptions.SectionPath);
        var props = section.GetProperty("properties");

        props.TryGetProperty("Json", out _).Should().BeTrue();
        props.GetProperty("TreatSenderIdMismatchAsUnregistered").GetProperty("default").GetBoolean().Should().BeFalse();

        var retryProps = props.GetProperty("Retry").GetProperty("properties");
        retryProps.GetProperty("MaxAttempts").GetProperty("default").GetInt32().Should().Be(2);
        retryProps.GetProperty("MaxDelay").GetProperty("default").GetString().Should().Be("00:05:00");

        ConfigurationSchemaTestHelper.AssertAllPropertiesHaveDescriptions(section);
        ConfigurationSchemaTestHelper.AssertAllPropertiesHaveDescriptions(props.GetProperty("Retry"));

        await ConfigurationSchemaTestHelper.AssertPayloadsAsync(
            schemaJson,
            validDefaultPayload: """
            {
              "Headless": {
                "PushNotifications": {
                  "Firebase": {
                    "Json": "{}",
                    "TreatSenderIdMismatchAsUnregistered": true,
                    "Retry": {
                      "MaxAttempts": 3,
                      "MaxDelay": "00:10:00"
                    }
                  }
                }
              }
            }
            """,
            validNamedPayload: """
            {
              "Headless": {
                "PushNotifications": {
                  "Firebase": {
                    "driver": {
                      "Json": "{}",
                      "Retry": {
                        "MaxAttempts": 0
                      }
                    }
                  }
                }
              }
            }
            """,
            unknownDefaultKeyPayload: """{ "Headless": { "PushNotifications": { "Firebase": { "Jsn": "{}" } } } }""",
            unknownNamedKeyPayload: """{ "Headless": { "PushNotifications": { "Firebase": { "driver": { "Jsn": "{}" } } } } }""",
            AbortToken
        );
    }

    [Fact]
    public void should_bind_default_and_named_sections_via_parameterless_use_firebase_without_inheriting_defaults()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Headless:PushNotifications:Firebase:Json"] = """{"project":"default"}""",
                    ["Headless:PushNotifications:Firebase:TreatSenderIdMismatchAsUnregistered"] = "true",
                    ["Headless:PushNotifications:Firebase:Retry:MaxAttempts"] = "4",
                    ["Headless:PushNotifications:Firebase:driver:Json"] = """{"project":"driver"}""",
                }
            )
            .Build();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddHeadlessPushNotifications(static setup =>
        {
            setup.UseFirebase();
            setup.AddNamed("driver", static i => i.UseFirebase());
        });

        using var provider = services.BuildServiceProvider();
        var monitor = provider.GetRequiredService<IOptionsMonitor<FirebaseOptions>>();

        var defaultOptions = monitor.CurrentValue;
        defaultOptions.Json.Should().Be("""{"project":"default"}""");
        defaultOptions.TreatSenderIdMismatchAsUnregistered.Should().BeTrue();
        defaultOptions.Retry.MaxAttempts.Should().Be(4);

        var driverOptions = monitor.Get("driver");
        driverOptions.Json.Should().Be("""{"project":"driver"}""");
        driverOptions.TreatSenderIdMismatchAsUnregistered.Should().BeFalse();
        driverOptions.Retry.MaxAttempts.Should().Be(2);

        provider.GetRequiredService<IPushNotificationService>().Should().BeOfType<FcmPushNotificationService>();
        provider
            .GetRequiredKeyedService<IPushNotificationService>("driver")
            .Should()
            .BeOfType<FcmPushNotificationService>();
    }

    [Fact]
    public void should_report_configuration_key_when_parameterless_default_or_named_firebase_options_are_invalid()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Headless:PushNotifications:Firebase:Retry:MaxAttempts"] = "2",
                    ["Headless:PushNotifications:Firebase:driver:Retry:MaxAttempts"] = "2",
                }
            )
            .Build();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddHeadlessPushNotifications(static setup =>
        {
            setup.UseFirebase();
            setup.AddNamed("driver", static i => i.UseFirebase());
        });

        using var provider = services.BuildServiceProvider();
        var monitor = provider.GetRequiredService<IOptionsMonitor<FirebaseOptions>>();

        var defaultAct = () => monitor.CurrentValue;
        defaultAct
            .Should()
            .Throw<OptionsValidationException>()
            .Which.Failures.Should()
            .Contain(static failure =>
                failure.Contains("Headless:PushNotifications:Firebase:Json", StringComparison.Ordinal)
            );

        var namedAct = () => monitor.Get("driver");
        namedAct
            .Should()
            .Throw<OptionsValidationException>()
            .Which.Failures.Should()
            .Contain(static failure =>
                failure.Contains("Headless:PushNotifications:Firebase:driver:Json", StringComparison.Ordinal)
            );
    }
}
