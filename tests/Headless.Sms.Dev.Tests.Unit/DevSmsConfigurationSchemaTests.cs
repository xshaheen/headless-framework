// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text.Json;
using Headless.Sms;
using Headless.Sms.Dev;
using Headless.Testing.Tests;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Tests;

public sealed class DevSmsConfigurationSchemaTests : TestBase
{
    [Fact]
    public async Task should_validate_dev_sms_schema_contents_defaults_and_payloads()
    {
        DevSmsOptions.SectionPath.Should().Be("Headless:Sms:Dev");

        var schemaJson = await ConfigurationSchemaTestHelper.ReadSchemaJsonAsync("Headless.Sms.Dev", AbortToken);
        using var doc = JsonDocument.Parse(schemaJson);

        var section = ConfigurationSchemaTestHelper.GetSectionElement(doc, DevSmsOptions.SectionPath);
        var props = section.GetProperty("properties");

        props.GetProperty("CaptureCapacity").GetProperty("default").GetInt32().Should().Be(500);
        props.TryGetProperty("FilePath", out _).Should().BeTrue();
        ConfigurationSchemaTestHelper.AssertAllPropertiesHaveDescriptions(section);

        await ConfigurationSchemaTestHelper.AssertPayloadsAsync(
            schemaJson,
            validDefaultPayload: """{ "Headless": { "Sms": { "Dev": { "FilePath": "sms.txt", "CaptureCapacity": 200 } } } }""",
            validNamedPayload: """{ "Headless": { "Sms": { "Dev": { "otp": { "CaptureCapacity": 100 } } } } }""",
            unknownDefaultKeyPayload: """{ "Headless": { "Sms": { "Dev": { "CaptureCapacty": 100 } } } }""",
            unknownNamedKeyPayload: """{ "Headless": { "Sms": { "Dev": { "otp": { "CaptureCapacty": 100 } } } } }""",
            AbortToken
        );
    }

    [Fact]
    public void should_bind_default_and_named_sections_via_parameterless_use_development_without_inheriting_defaults()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Headless:Sms:Dev:CaptureCapacity"] = "42",
                    ["Headless:Sms:Dev:FilePath"] = "default.txt",
                    ["Headless:Sms:Dev:otp:FilePath"] = "otp.txt",
                }
            )
            .Build();

        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddHeadlessSms(static setup =>
        {
            setup.UseDevelopment();
            setup.AddNamed("otp", static i => i.UseDevelopment());
        });

        using var provider = services.BuildServiceProvider();
        var monitor = provider.GetRequiredService<IOptionsMonitor<DevSmsOptions>>();

        var defaultOptions = monitor.CurrentValue;
        defaultOptions.CaptureCapacity.Should().Be(42);
        defaultOptions.FilePath.Should().Be("default.txt");

        var otpOptions = monitor.Get("otp");
        otpOptions.FilePath.Should().Be("otp.txt");
        otpOptions.CaptureCapacity.Should().Be(500);
    }

    [Fact]
    public void should_report_configuration_key_when_parameterless_default_or_named_dev_sms_options_are_invalid()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Headless:Sms:Dev:CaptureCapacity"] = "0",
                    ["Headless:Sms:Dev:otp:CaptureCapacity"] = "-1",
                }
            )
            .Build();

        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddHeadlessSms(static setup =>
        {
            setup.UseDevelopment();
            setup.AddNamed("otp", static i => i.UseDevelopment());
        });

        using var provider = services.BuildServiceProvider();
        var monitor = provider.GetRequiredService<IOptionsMonitor<DevSmsOptions>>();

        var defaultAct = () => monitor.CurrentValue;
        defaultAct
            .Should()
            .Throw<OptionsValidationException>()
            .Which.Failures.Should()
            .Contain(static failure => failure.Contains("Headless:Sms:Dev:CaptureCapacity", StringComparison.Ordinal));

        var namedAct = () => monitor.Get("otp");
        namedAct
            .Should()
            .Throw<OptionsValidationException>()
            .Which.Failures.Should()
            .Contain(static failure =>
                failure.Contains("Headless:Sms:Dev:otp:CaptureCapacity", StringComparison.Ordinal)
            );
    }

    [Fact]
    public void should_reload_dev_sms_options_when_configuration_reloads()
    {
        var values = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["Headless:Sms:Dev:CaptureCapacity"] = "10",
            ["Headless:Sms:Dev:otp:CaptureCapacity"] = "20",
        };
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(values).Build();

        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddHeadlessSms(static setup =>
        {
            setup.UseDevelopment();
            setup.AddNamed("otp", static i => i.UseDevelopment());
        });

        using var provider = services.BuildServiceProvider();
        var monitor = provider.GetRequiredService<IOptionsMonitor<DevSmsOptions>>();

        monitor.CurrentValue.CaptureCapacity.Should().Be(10);
        monitor.Get("otp").CaptureCapacity.Should().Be(20);

        configuration["Headless:Sms:Dev:CaptureCapacity"] = "75";
        configuration["Headless:Sms:Dev:otp:CaptureCapacity"] = "90";
        configuration.Reload();

        monitor.CurrentValue.CaptureCapacity.Should().Be(75);
        monitor.Get("otp").CaptureCapacity.Should().Be(90);
    }
}
