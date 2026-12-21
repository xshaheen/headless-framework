// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text.Json;
using Headless.Sms;
using Headless.Sms.Cequens;
using Headless.Testing.Tests;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Tests;

public sealed class CequensConfigurationSchemaTests : TestBase
{
    [Fact]
    public async Task should_validate_cequens_schema_contents_defaults_and_payloads()
    {
        CequensSmsOptions.SectionPath.Should().Be("Headless:Sms:Cequens");

        var schemaJson = await ConfigurationSchemaTestHelper.ReadSchemaJsonAsync("Headless.Sms.Cequens", AbortToken);
        using var doc = JsonDocument.Parse(schemaJson);

        var section = ConfigurationSchemaTestHelper.GetSectionElement(doc, CequensSmsOptions.SectionPath);
        var props = section.GetProperty("properties");

        props
            .GetProperty("SingleSmsEndpoint")
            .GetProperty("default")
            .GetString()
            .Should()
            .Be("https://apis.cequens.com/sms/v1/messages");
        props
            .GetProperty("TokenEndpoint")
            .GetProperty("default")
            .GetString()
            .Should()
            .Be("https://apis.cequens.com/auth/v1/tokens");
        ConfigurationSchemaTestHelper.AssertAllPropertiesHaveDescriptions(section);

        await ConfigurationSchemaTestHelper.AssertPayloadsAsync(
            schemaJson,
            validDefaultPayload: """
            {
              "Headless": {
                "Sms": {
                  "Cequens": {
                    "ApiKey": "api-key",
                    "UserName": "user",
                    "SenderName": "MyApp",
                    "Token": null
                  }
                }
              }
            }
            """,
            validNamedPayload: """
            {
              "Headless": {
                "Sms": {
                  "Cequens": {
                    "otp": {
                      "ApiKey": "otp-key",
                      "UserName": "otp-user",
                      "SenderName": "MyOtp"
                    }
                  }
                }
              }
            }
            """,
            unknownDefaultKeyPayload: """{ "Headless": { "Sms": { "Cequens": { "ApiKy": "typo" } } } }""",
            unknownNamedKeyPayload: """{ "Headless": { "Sms": { "Cequens": { "otp": { "ApiKy": "typo" } } } } }""",
            AbortToken
        );
    }

    [Fact]
    public void should_bind_default_and_named_sections_via_parameterless_use_cequens_without_inheriting_defaults()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Headless:Sms:Cequens:ApiKey"] = "default-key",
                    ["Headless:Sms:Cequens:UserName"] = "default-user",
                    ["Headless:Sms:Cequens:SenderName"] = "DEFAULT",
                    ["Headless:Sms:Cequens:Token"] = "default-token",
                    ["Headless:Sms:Cequens:otp:ApiKey"] = "otp-key",
                    ["Headless:Sms:Cequens:otp:UserName"] = "otp-user",
                    ["Headless:Sms:Cequens:otp:SenderName"] = "OTP",
                }
            )
            .Build();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddHeadlessSms(static setup =>
        {
            setup.UseCequens();
            setup.AddNamed("otp", static i => i.UseCequens());
        });

        using var provider = services.BuildServiceProvider();
        var monitor = provider.GetRequiredService<IOptionsMonitor<CequensSmsOptions>>();

        var defaultOptions = monitor.CurrentValue;
        defaultOptions.ApiKey.Should().Be("default-key");
        defaultOptions.Token.Should().Be("default-token");

        var otpOptions = monitor.Get("otp");
        otpOptions.ApiKey.Should().Be("otp-key");
        otpOptions.SenderName.Should().Be("OTP");
        otpOptions.Token.Should().BeNull();

        provider.GetRequiredService<ISmsSender>().Should().BeOfType<CequensSmsSender>();
        provider.GetRequiredKeyedService<ISmsSender>("otp").Should().BeOfType<CequensSmsSender>();
    }

    [Fact]
    public void should_report_configuration_key_when_parameterless_default_or_named_cequens_options_are_invalid()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Headless:Sms:Cequens:UserName"] = "user",
                    ["Headless:Sms:Cequens:SenderName"] = "DEFAULT",
                    ["Headless:Sms:Cequens:otp:UserName"] = "otp-user",
                    ["Headless:Sms:Cequens:otp:SenderName"] = "OTP",
                }
            )
            .Build();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddHeadlessSms(static setup =>
        {
            setup.UseCequens();
            setup.AddNamed("otp", static i => i.UseCequens());
        });

        using var provider = services.BuildServiceProvider();
        var monitor = provider.GetRequiredService<IOptionsMonitor<CequensSmsOptions>>();

        var defaultAct = () => monitor.CurrentValue;
        defaultAct
            .Should()
            .Throw<OptionsValidationException>()
            .Which.Failures.Should()
            .Contain(static failure => failure.Contains("Headless:Sms:Cequens:ApiKey", StringComparison.Ordinal));

        var namedAct = () => monitor.Get("otp");
        namedAct
            .Should()
            .Throw<OptionsValidationException>()
            .Which.Failures.Should()
            .Contain(static failure => failure.Contains("Headless:Sms:Cequens:otp:ApiKey", StringComparison.Ordinal));
    }
}
