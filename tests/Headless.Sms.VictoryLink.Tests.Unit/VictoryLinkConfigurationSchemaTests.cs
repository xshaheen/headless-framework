// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text.Json;
using Headless.Sms;
using Headless.Sms.VictoryLink;
using Headless.Testing.Tests;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Tests;

public sealed class VictoryLinkConfigurationSchemaTests : TestBase
{
    [Fact]
    public async Task should_validate_victory_link_schema_contents_defaults_and_payloads()
    {
        VictoryLinkSmsOptions.SectionPath.Should().Be("Headless:Sms:VictoryLink");

        var schemaJson = await ConfigurationSchemaTestHelper.ReadSchemaJsonAsync(
            "Headless.Sms.VictoryLink",
            AbortToken
        );
        using var doc = JsonDocument.Parse(schemaJson);

        var section = ConfigurationSchemaTestHelper.GetSectionElement(doc, VictoryLinkSmsOptions.SectionPath);
        var props = section.GetProperty("properties");

        props
            .GetProperty("Endpoint")
            .GetProperty("default")
            .GetString()
            .Should()
            .Be("https://smsvas.vlserv.com/VLSMSPlatformResellerAPI/NewSendingAPI/api/SMSSender/SendSMS");
        ConfigurationSchemaTestHelper.AssertAllPropertiesHaveDescriptions(section);

        await ConfigurationSchemaTestHelper.AssertPayloadsAsync(
            schemaJson,
            validDefaultPayload: """
            {
              "Headless": {
                "Sms": {
                  "VictoryLink": {
                    "Sender": "MyApp",
                    "UserName": "user",
                    "Password": "secret"
                  }
                }
              }
            }
            """,
            validNamedPayload: """
            {
              "Headless": {
                "Sms": {
                  "VictoryLink": {
                    "otp": {
                      "Sender": "MyOtp",
                      "UserName": "otp-user",
                      "Password": "secret"
                    }
                  }
                }
              }
            }
            """,
            unknownDefaultKeyPayload: """{ "Headless": { "Sms": { "VictoryLink": { "Sendr": "MyApp" } } } }""",
            unknownNamedKeyPayload: """{ "Headless": { "Sms": { "VictoryLink": { "otp": { "Sendr": "MyOtp" } } } } }""",
            AbortToken
        );
    }

    [Fact]
    public void should_bind_default_and_named_sections_via_parameterless_use_victory_link_without_inheriting_defaults()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Headless:Sms:VictoryLink:Sender"] = "DEFAULT",
                    ["Headless:Sms:VictoryLink:UserName"] = "default-user",
                    ["Headless:Sms:VictoryLink:Password"] = "default-pass",
                    ["Headless:Sms:VictoryLink:Endpoint"] = "https://custom.victorylink.test/sms",
                    ["Headless:Sms:VictoryLink:otp:Sender"] = "OTP",
                    ["Headless:Sms:VictoryLink:otp:UserName"] = "otp-user",
                    ["Headless:Sms:VictoryLink:otp:Password"] = "otp-pass",
                }
            )
            .Build();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddHeadlessSms(static setup =>
        {
            setup.UseVictoryLink();
            setup.AddNamed("otp", static i => i.UseVictoryLink());
        });

        using var provider = services.BuildServiceProvider();
        var monitor = provider.GetRequiredService<IOptionsMonitor<VictoryLinkSmsOptions>>();

        monitor.CurrentValue.Endpoint.Should().Be("https://custom.victorylink.test/sms");

        var otpOptions = monitor.Get("otp");
        otpOptions.Sender.Should().Be("OTP");
        otpOptions
            .Endpoint.Should()
            .Be("https://smsvas.vlserv.com/VLSMSPlatformResellerAPI/NewSendingAPI/api/SMSSender/SendSMS");

        provider.GetRequiredService<ISmsSender>().Should().BeOfType<VictoryLinkSmsSender>();
        provider.GetRequiredKeyedService<ISmsSender>("otp").Should().BeOfType<VictoryLinkSmsSender>();
    }

    [Fact]
    public void should_report_configuration_key_when_parameterless_default_or_named_victory_link_options_are_invalid()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Headless:Sms:VictoryLink:UserName"] = "default-user",
                    ["Headless:Sms:VictoryLink:Password"] = "default-pass",
                    ["Headless:Sms:VictoryLink:otp:UserName"] = "otp-user",
                    ["Headless:Sms:VictoryLink:otp:Password"] = "otp-pass",
                }
            )
            .Build();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddHeadlessSms(static setup =>
        {
            setup.UseVictoryLink();
            setup.AddNamed("otp", static i => i.UseVictoryLink());
        });

        using var provider = services.BuildServiceProvider();
        var monitor = provider.GetRequiredService<IOptionsMonitor<VictoryLinkSmsOptions>>();

        var defaultAct = () => monitor.CurrentValue;
        defaultAct
            .Should()
            .Throw<OptionsValidationException>()
            .Which.Failures.Should()
            .Contain(static failure => failure.Contains("Headless:Sms:VictoryLink:Sender", StringComparison.Ordinal));

        var namedAct = () => monitor.Get("otp");
        namedAct
            .Should()
            .Throw<OptionsValidationException>()
            .Which.Failures.Should()
            .Contain(static failure =>
                failure.Contains("Headless:Sms:VictoryLink:otp:Sender", StringComparison.Ordinal)
            );
    }
}
