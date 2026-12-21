// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text.Json;
using Headless.Sms;
using Headless.Sms.Connekio;
using Headless.Testing.Tests;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Tests;

public sealed class ConnekioConfigurationSchemaTests : TestBase
{
    [Fact]
    public async Task should_validate_connekio_schema_contents_defaults_and_payloads()
    {
        ConnekioSmsOptions.SectionPath.Should().Be("Headless:Sms:Connekio");

        var schemaJson = await ConfigurationSchemaTestHelper.ReadSchemaJsonAsync("Headless.Sms.Connekio", AbortToken);
        using var doc = JsonDocument.Parse(schemaJson);

        var section = ConfigurationSchemaTestHelper.GetSectionElement(doc, ConnekioSmsOptions.SectionPath);
        var props = section.GetProperty("properties");

        props
            .GetProperty("SingleSmsEndpoint")
            .GetProperty("default")
            .GetString()
            .Should()
            .Be("https://api.connekio.com/sms/single");
        props
            .GetProperty("BatchSmsEndpoint")
            .GetProperty("default")
            .GetString()
            .Should()
            .Be("https://api.connekio.com/sms/batch");
        ConfigurationSchemaTestHelper.AssertAllPropertiesHaveDescriptions(section);

        await ConfigurationSchemaTestHelper.AssertPayloadsAsync(
            schemaJson,
            validDefaultPayload: """
            {
              "Headless": {
                "Sms": {
                  "Connekio": {
                    "Sender": "MyApp",
                    "AccountId": "acct-1",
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
                  "Connekio": {
                    "marketing": {
                      "Sender": "MyMkt",
                      "AccountId": "acct-2",
                      "UserName": "mkt-user",
                      "Password": "secret"
                    }
                  }
                }
              }
            }
            """,
            unknownDefaultKeyPayload: """{ "Headless": { "Sms": { "Connekio": { "Sendr": "MyApp" } } } }""",
            unknownNamedKeyPayload: """{ "Headless": { "Sms": { "Connekio": { "marketing": { "Sendr": "MyMkt" } } } } }""",
            AbortToken
        );
    }

    [Fact]
    public void should_bind_default_and_named_sections_via_parameterless_use_connekio_without_inheriting_defaults()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Headless:Sms:Connekio:Sender"] = "DEFAULT",
                    ["Headless:Sms:Connekio:AccountId"] = "acct-default",
                    ["Headless:Sms:Connekio:UserName"] = "user-default",
                    ["Headless:Sms:Connekio:Password"] = "pass-default",
                    ["Headless:Sms:Connekio:SingleSmsEndpoint"] = "https://custom.connekio.test/single",
                    ["Headless:Sms:Connekio:marketing:Sender"] = "MKT",
                    ["Headless:Sms:Connekio:marketing:AccountId"] = "acct-mkt",
                    ["Headless:Sms:Connekio:marketing:UserName"] = "user-mkt",
                    ["Headless:Sms:Connekio:marketing:Password"] = "pass-mkt",
                }
            )
            .Build();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddHeadlessSms(static setup =>
        {
            setup.UseConnekio();
            setup.AddNamed("marketing", static i => i.UseConnekio());
        });

        using var provider = services.BuildServiceProvider();
        var monitor = provider.GetRequiredService<IOptionsMonitor<ConnekioSmsOptions>>();

        var defaultOptions = monitor.CurrentValue;
        defaultOptions.Sender.Should().Be("DEFAULT");
        defaultOptions.SingleSmsEndpoint.Should().Be("https://custom.connekio.test/single");

        var marketingOptions = monitor.Get("marketing");
        marketingOptions.Sender.Should().Be("MKT");
        marketingOptions.SingleSmsEndpoint.Should().Be("https://api.connekio.com/sms/single");

        provider.GetRequiredService<ISmsSender>().Should().BeOfType<ConnekioSmsSender>();
        provider.GetRequiredKeyedService<ISmsSender>("marketing").Should().BeOfType<ConnekioSmsSender>();
    }

    [Fact]
    public void should_report_configuration_key_when_parameterless_default_or_named_connekio_options_are_invalid()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Headless:Sms:Connekio:Sender"] = "DEFAULT",
                    ["Headless:Sms:Connekio:UserName"] = "user",
                    ["Headless:Sms:Connekio:Password"] = "pass",
                    ["Headless:Sms:Connekio:marketing:Sender"] = "MKT",
                    ["Headless:Sms:Connekio:marketing:UserName"] = "user",
                    ["Headless:Sms:Connekio:marketing:Password"] = "pass",
                }
            )
            .Build();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddHeadlessSms(static setup =>
        {
            setup.UseConnekio();
            setup.AddNamed("marketing", static i => i.UseConnekio());
        });

        using var provider = services.BuildServiceProvider();
        var monitor = provider.GetRequiredService<IOptionsMonitor<ConnekioSmsOptions>>();

        var defaultAct = () => monitor.CurrentValue;
        defaultAct
            .Should()
            .Throw<OptionsValidationException>()
            .Which.Failures.Should()
            .Contain(static failure => failure.Contains("Headless:Sms:Connekio:AccountId", StringComparison.Ordinal));

        var namedAct = () => monitor.Get("marketing");
        namedAct
            .Should()
            .Throw<OptionsValidationException>()
            .Which.Failures.Should()
            .Contain(static failure =>
                failure.Contains("Headless:Sms:Connekio:marketing:AccountId", StringComparison.Ordinal)
            );
    }
}
