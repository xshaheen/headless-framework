// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text.Json;
using Headless.Sms;
using Headless.Sms.Infobip;
using Headless.Testing.Tests;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Tests;

public sealed class InfobipConfigurationSchemaTests : TestBase
{
    [Fact]
    public async Task should_validate_infobip_schema_contents_and_payloads()
    {
        InfobipSmsOptions.SectionPath.Should().Be("Headless:Sms:Infobip");

        var schemaJson = await ConfigurationSchemaTestHelper.ReadSchemaJsonAsync("Headless.Sms.Infobip", AbortToken);
        using var doc = JsonDocument.Parse(schemaJson);

        var section = ConfigurationSchemaTestHelper.GetSectionElement(doc, InfobipSmsOptions.SectionPath);
        var props = section.GetProperty("properties");

        props.TryGetProperty("Sender", out _).Should().BeTrue();
        props.TryGetProperty("ApiKey", out _).Should().BeTrue();
        props.TryGetProperty("BasePath", out _).Should().BeTrue();
        ConfigurationSchemaTestHelper.AssertAllPropertiesHaveDescriptions(section);

        await ConfigurationSchemaTestHelper.AssertPayloadsAsync(
            schemaJson,
            validDefaultPayload: """
            {
              "Headless": {
                "Sms": {
                  "Infobip": {
                    "Sender": "MyApp",
                    "ApiKey": "api-key",
                    "BasePath": "https://abc.api.infobip.com"
                  }
                }
              }
            }
            """,
            validNamedPayload: """
            {
              "Headless": {
                "Sms": {
                  "Infobip": {
                    "marketing": {
                      "Sender": "MyMkt",
                      "ApiKey": "mkt-key",
                      "BasePath": "https://mkt.api.infobip.com"
                    }
                  }
                }
              }
            }
            """,
            unknownDefaultKeyPayload: """{ "Headless": { "Sms": { "Infobip": { "BaseUrl": "https://abc.api.infobip.com" } } } }""",
            unknownNamedKeyPayload: """{ "Headless": { "Sms": { "Infobip": { "marketing": { "BaseUrl": "https://mkt.api.infobip.com" } } } } }""",
            AbortToken
        );
    }

    [Fact]
    public void should_bind_default_and_named_sections_via_parameterless_use_infobip_without_inheriting_defaults()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Headless:Sms:Infobip:Sender"] = "DEFAULT",
                    ["Headless:Sms:Infobip:ApiKey"] = "default-key",
                    ["Headless:Sms:Infobip:BasePath"] = "https://default.api.infobip.com",
                    ["Headless:Sms:Infobip:marketing:Sender"] = "MKT",
                    ["Headless:Sms:Infobip:marketing:ApiKey"] = "mkt-key",
                    ["Headless:Sms:Infobip:marketing:BasePath"] = "https://mkt.api.infobip.com",
                    ["Headless:Sms:Infobip:no-inherit:Sender"] = "NOINHERIT",
                    ["Headless:Sms:Infobip:no-inherit:ApiKey"] = "no-inherit-key",
                }
            )
            .Build();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddHeadlessSms(static setup =>
        {
            setup.UseInfobip();
            setup.AddNamed("marketing", static i => i.UseInfobip());
            setup.AddNamed("no-inherit", static i => i.UseInfobip());
        });

        using var provider = services.BuildServiceProvider();
        var monitor = provider.GetRequiredService<IOptionsMonitor<InfobipSmsOptions>>();

        monitor.CurrentValue.BasePath.Should().Be("https://default.api.infobip.com");
        monitor.Get("marketing").BasePath.Should().Be("https://mkt.api.infobip.com");
        monitor.Get("marketing").Sender.Should().Be("MKT");

        // Named instance with BasePath omitted must not inherit the default section's BasePath.
        var noInheritAct = () => monitor.Get("no-inherit");
        noInheritAct
            .Should()
            .Throw<OptionsValidationException>()
            .Which.Failures.Should()
            .Contain(static failure =>
                failure.Contains("Headless:Sms:Infobip:no-inherit:BasePath", StringComparison.Ordinal)
            );

        provider.GetRequiredService<ISmsSender>().Should().BeOfType<InfobipSmsSender>();
        provider.GetRequiredKeyedService<ISmsSender>("marketing").Should().BeOfType<InfobipSmsSender>();
    }

    [Fact]
    public void should_report_configuration_key_when_parameterless_default_or_named_infobip_options_are_invalid()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Headless:Sms:Infobip:Sender"] = "DEFAULT",
                    ["Headless:Sms:Infobip:ApiKey"] = "default-key",
                    ["Headless:Sms:Infobip:BasePath"] = "http://insecure.example.com",
                    ["Headless:Sms:Infobip:marketing:Sender"] = "MKT",
                    ["Headless:Sms:Infobip:marketing:ApiKey"] = "mkt-key",
                }
            )
            .Build();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddHeadlessSms(static setup =>
        {
            setup.UseInfobip();
            setup.AddNamed("marketing", static i => i.UseInfobip());
        });

        using var provider = services.BuildServiceProvider();
        var monitor = provider.GetRequiredService<IOptionsMonitor<InfobipSmsOptions>>();

        var defaultAct = () => monitor.CurrentValue;
        defaultAct
            .Should()
            .Throw<OptionsValidationException>()
            .Which.Failures.Should()
            .Contain(static failure => failure.Contains("Headless:Sms:Infobip:BasePath", StringComparison.Ordinal));

        var namedAct = () => monitor.Get("marketing");
        namedAct
            .Should()
            .Throw<OptionsValidationException>()
            .Which.Failures.Should()
            .Contain(static failure =>
                failure.Contains("Headless:Sms:Infobip:marketing:BasePath", StringComparison.Ordinal)
            );
    }
}
