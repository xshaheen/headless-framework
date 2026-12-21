// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text.Json;
using Headless.Sms;
using Headless.Sms.Twilio;
using Headless.Testing.Tests;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Tests;

public sealed class TwilioConfigurationSchemaTests : TestBase
{
    private const string _DefaultSid = "AC00000000000000000000000000000001";
    private const string _MarketingSid = "AC00000000000000000000000000000002";

    [Fact]
    public async Task should_validate_twilio_schema_contents_enums_and_payloads()
    {
        TwilioSmsOptions.SectionPath.Should().Be("Headless:Sms:Twilio");

        var schemaJson = await ConfigurationSchemaTestHelper.ReadSchemaJsonAsync("Headless.Sms.Twilio", AbortToken);
        using var doc = JsonDocument.Parse(schemaJson);

        var section = ConfigurationSchemaTestHelper.GetSectionElement(doc, TwilioSmsOptions.SectionPath);
        var props = section.GetProperty("properties");

        var contentEnum = props
            .GetProperty("ContentRetention")
            .GetProperty("enum")
            .EnumerateArray()
            .Select(static x => x.ValueKind == JsonValueKind.Null ? null : x.GetString())
            .ToArray();
        contentEnum.Should().BeEquivalentTo(["Retain", "Discard", null]);

        var addressEnum = props
            .GetProperty("AddressRetention")
            .GetProperty("enum")
            .EnumerateArray()
            .Select(static x => x.ValueKind == JsonValueKind.Null ? null : x.GetString())
            .ToArray();
        addressEnum.Should().BeEquivalentTo(["Retain", "Obfuscate", null]);

        ConfigurationSchemaTestHelper.AssertAllPropertiesHaveDescriptions(section);

        await ConfigurationSchemaTestHelper.AssertPayloadsAsync(
            schemaJson,
            validDefaultPayload: """
            {
              "Headless": {
                "Sms": {
                  "Twilio": {
                    "Sid": "AC00000000000000000000000000000001",
                    "AuthToken": "token",
                    "From": "+12025551234",
                    "ValidityPeriod": "00:05:00",
                    "ContentRetention": "Discard",
                    "AddressRetention": "Obfuscate",
                    "SmartEncoded": true
                  }
                }
              }
            }
            """,
            validNamedPayload: """
            {
              "Headless": {
                "Sms": {
                  "Twilio": {
                    "marketing": {
                      "Sid": "AC00000000000000000000000000000002",
                      "AuthToken": "token",
                      "From": "MyBrand",
                      "ContentRetention": null
                    }
                  }
                }
              }
            }
            """,
            unknownDefaultKeyPayload: """{ "Headless": { "Sms": { "Twilio": { "AccountSid": "AC00000000000000000000000000000001" } } } }""",
            unknownNamedKeyPayload: """{ "Headless": { "Sms": { "Twilio": { "marketing": { "AccountSid": "AC00000000000000000000000000000002" } } } } }""",
            AbortToken,
            """{ "Headless": { "Sms": { "Twilio": { "ContentRetention": "InvalidPolicy" } } } }""",
            """{ "Headless": { "Sms": { "Twilio": { "AddressRetention": "InvalidPolicy" } } } }"""
        );
    }

    [Fact]
    public void should_bind_default_and_named_sections_via_parameterless_use_twilio_without_inheriting_defaults()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Headless:Sms:Twilio:Sid"] = _DefaultSid,
                    ["Headless:Sms:Twilio:AuthToken"] = "default-token",
                    ["Headless:Sms:Twilio:From"] = "+12025551234",
                    ["Headless:Sms:Twilio:Region"] = "ie1",
                    ["Headless:Sms:Twilio:marketing:Sid"] = _MarketingSid,
                    ["Headless:Sms:Twilio:marketing:AuthToken"] = "mkt-token",
                    ["Headless:Sms:Twilio:marketing:From"] = "+12025559999",
                }
            )
            .Build();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddHeadlessSms(static setup =>
        {
            setup.UseTwilio();
            setup.AddNamed("marketing", static i => i.UseTwilio());
        });

        using var provider = services.BuildServiceProvider();
        var monitor = provider.GetRequiredService<IOptionsMonitor<TwilioSmsOptions>>();

        var defaultOptions = monitor.CurrentValue;
        defaultOptions.Sid.Should().Be(_DefaultSid);
        defaultOptions.Region.Should().Be("ie1");

        var marketingOptions = monitor.Get("marketing");
        marketingOptions.Sid.Should().Be(_MarketingSid);
        marketingOptions.From.Should().Be("+12025559999");
        marketingOptions.Region.Should().BeNull();

        provider.GetRequiredService<ISmsSender>().Should().BeOfType<TwilioSmsSender>();
        provider.GetRequiredKeyedService<ISmsSender>("marketing").Should().BeOfType<TwilioSmsSender>();
    }

    [Fact]
    public void should_report_configuration_key_when_parameterless_default_or_named_twilio_options_are_invalid()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Headless:Sms:Twilio:AuthToken"] = "default-token",
                    ["Headless:Sms:Twilio:From"] = "+12025551234",
                    ["Headless:Sms:Twilio:marketing:AuthToken"] = "mkt-token",
                    ["Headless:Sms:Twilio:marketing:From"] = "+12025559999",
                }
            )
            .Build();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddHeadlessSms(static setup =>
        {
            setup.UseTwilio();
            setup.AddNamed("marketing", static i => i.UseTwilio());
        });

        using var provider = services.BuildServiceProvider();
        var monitor = provider.GetRequiredService<IOptionsMonitor<TwilioSmsOptions>>();

        var defaultAct = () => monitor.CurrentValue;
        defaultAct
            .Should()
            .Throw<OptionsValidationException>()
            .Which.Failures.Should()
            .Contain(static failure => failure.Contains("Headless:Sms:Twilio:Sid", StringComparison.Ordinal));

        var namedAct = () => monitor.Get("marketing");
        namedAct
            .Should()
            .Throw<OptionsValidationException>()
            .Which.Failures.Should()
            .Contain(static failure => failure.Contains("Headless:Sms:Twilio:marketing:Sid", StringComparison.Ordinal));
    }
}
