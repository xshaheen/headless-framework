// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text.Json;
using Headless.Sms;
using Headless.Sms.Vodafone;
using Headless.Testing.Tests;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Tests;

public sealed class VodafoneConfigurationSchemaTests : TestBase
{
    [Fact]
    public async Task should_validate_vodafone_schema_contents_defaults_and_payloads()
    {
        VodafoneSmsOptions.SectionPath.Should().Be("Headless:Sms:Vodafone");

        var schemaJson = await ConfigurationSchemaTestHelper.ReadSchemaJsonAsync("Headless.Sms.Vodafone", AbortToken);
        using var doc = JsonDocument.Parse(schemaJson);

        var section = ConfigurationSchemaTestHelper.GetSectionElement(doc, VodafoneSmsOptions.SectionPath);
        var props = section.GetProperty("properties");

        props
            .GetProperty("SendSmsEndpoint")
            .GetProperty("default")
            .GetString()
            .Should()
            .Be("https://e3len.vodafone.com.eg/web2sms/sms/submit/");
        ConfigurationSchemaTestHelper.AssertAllPropertiesHaveDescriptions(section);

        await ConfigurationSchemaTestHelper.AssertPayloadsAsync(
            schemaJson,
            validDefaultPayload: """
            {
              "Headless": {
                "Sms": {
                  "Vodafone": {
                    "Sender": "MyApp",
                    "AccountId": "acct-1",
                    "Password": "secret",
                    "SecureHash": "hash-1"
                  }
                }
              }
            }
            """,
            validNamedPayload: """
            {
              "Headless": {
                "Sms": {
                  "Vodafone": {
                    "promo": {
                      "Sender": "MyPromo",
                      "AccountId": "acct-2",
                      "Password": "secret",
                      "SecureHash": "hash-2"
                    }
                  }
                }
              }
            }
            """,
            unknownDefaultKeyPayload: """{ "Headless": { "Sms": { "Vodafone": { "SecurHash": "hash" } } } }""",
            unknownNamedKeyPayload: """{ "Headless": { "Sms": { "Vodafone": { "promo": { "SecurHash": "hash" } } } } }""",
            AbortToken
        );
    }

    [Fact]
    public void should_bind_default_and_named_sections_via_parameterless_use_vodafone_without_inheriting_defaults()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Headless:Sms:Vodafone:Sender"] = "DEFAULT",
                    ["Headless:Sms:Vodafone:AccountId"] = "acct-default",
                    ["Headless:Sms:Vodafone:Password"] = "pass-default",
                    ["Headless:Sms:Vodafone:SecureHash"] = "hash-default",
                    ["Headless:Sms:Vodafone:SendSmsEndpoint"] = "https://custom.vodafone.test/submit/",
                    ["Headless:Sms:Vodafone:promo:Sender"] = "PROMO",
                    ["Headless:Sms:Vodafone:promo:AccountId"] = "acct-promo",
                    ["Headless:Sms:Vodafone:promo:Password"] = "pass-promo",
                    ["Headless:Sms:Vodafone:promo:SecureHash"] = "hash-promo",
                }
            )
            .Build();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddHeadlessSms(static setup =>
        {
            setup.UseVodafone();
            setup.AddNamed("promo", static i => i.UseVodafone());
        });

        using var provider = services.BuildServiceProvider();
        var monitor = provider.GetRequiredService<IOptionsMonitor<VodafoneSmsOptions>>();

        monitor.CurrentValue.SendSmsEndpoint.Should().Be("https://custom.vodafone.test/submit/");

        var promoOptions = monitor.Get("promo");
        promoOptions.Sender.Should().Be("PROMO");
        promoOptions.SendSmsEndpoint.Should().Be("https://e3len.vodafone.com.eg/web2sms/sms/submit/");

        provider.GetRequiredService<ISmsSender>().Should().BeOfType<VodafoneSmsSender>();
        provider.GetRequiredKeyedService<ISmsSender>("promo").Should().BeOfType<VodafoneSmsSender>();
    }

    [Fact]
    public void should_report_configuration_key_when_parameterless_default_or_named_vodafone_options_are_invalid()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Headless:Sms:Vodafone:Sender"] = "DEFAULT",
                    ["Headless:Sms:Vodafone:AccountId"] = "acct",
                    ["Headless:Sms:Vodafone:Password"] = "pass",
                    ["Headless:Sms:Vodafone:promo:Sender"] = "PROMO",
                    ["Headless:Sms:Vodafone:promo:AccountId"] = "acct",
                    ["Headless:Sms:Vodafone:promo:Password"] = "pass",
                }
            )
            .Build();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddHeadlessSms(static setup =>
        {
            setup.UseVodafone();
            setup.AddNamed("promo", static i => i.UseVodafone());
        });

        using var provider = services.BuildServiceProvider();
        var monitor = provider.GetRequiredService<IOptionsMonitor<VodafoneSmsOptions>>();

        var defaultAct = () => monitor.CurrentValue;
        defaultAct
            .Should()
            .Throw<OptionsValidationException>()
            .Which.Failures.Should()
            .Contain(static failure => failure.Contains("Headless:Sms:Vodafone:SecureHash", StringComparison.Ordinal));

        var namedAct = () => monitor.Get("promo");
        namedAct
            .Should()
            .Throw<OptionsValidationException>()
            .Which.Failures.Should()
            .Contain(static failure =>
                failure.Contains("Headless:Sms:Vodafone:promo:SecureHash", StringComparison.Ordinal)
            );
    }
}
