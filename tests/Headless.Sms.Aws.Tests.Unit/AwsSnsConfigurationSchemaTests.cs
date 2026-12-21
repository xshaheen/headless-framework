// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text.Json;
using Amazon;
using Amazon.Extensions.NETCore.Setup;
using Amazon.Runtime;
using Headless.Sms;
using Headless.Sms.Aws;
using Headless.Testing.Tests;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Tests;

public sealed class AwsSnsConfigurationSchemaTests : TestBase
{
    [Fact]
    public async Task should_validate_aws_sns_schema_contents_and_payloads()
    {
        AwsSnsSmsOptions.SectionPath.Should().Be("Headless:Sms:Aws");

        var schemaJson = await ConfigurationSchemaTestHelper.ReadSchemaJsonAsync("Headless.Sms.Aws", AbortToken);
        using var doc = JsonDocument.Parse(schemaJson);

        var section = ConfigurationSchemaTestHelper.GetSectionElement(doc, AwsSnsSmsOptions.SectionPath);
        var props = section.GetProperty("properties");

        props.TryGetProperty("SenderId", out _).Should().BeTrue();
        props.TryGetProperty("MaxPrice", out _).Should().BeTrue();
        ConfigurationSchemaTestHelper.AssertAllPropertiesHaveDescriptions(section);

        await ConfigurationSchemaTestHelper.AssertPayloadsAsync(
            schemaJson,
            validDefaultPayload: """{ "Headless": { "Sms": { "Aws": { "SenderId": "MyApp", "MaxPrice": 0.05 } } } }""",
            validNamedPayload: """{ "Headless": { "Sms": { "Aws": { "otp": { "SenderId": "MyOtp", "MaxPrice": null } } } } }""",
            unknownDefaultKeyPayload: """{ "Headless": { "Sms": { "Aws": { "SendrId": "MyApp" } } } }""",
            unknownNamedKeyPayload: """{ "Headless": { "Sms": { "Aws": { "otp": { "SendrId": "MyOtp" } } } } }""",
            AbortToken
        );
    }

    [Fact]
    public void should_bind_default_and_named_sections_via_parameterless_use_aws_sns_without_inheriting_defaults()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Headless:Sms:Aws:SenderId"] = "DEFAULT-APP",
                    ["Headless:Sms:Aws:MaxPrice"] = "0.25",
                    ["Headless:Sms:Aws:otp:SenderId"] = "OTP-APP",
                }
            )
            .Build();

        var awsOptions = new AWSOptions
        {
            Region = RegionEndpoint.USEast1,
            Credentials = new BasicAWSCredentials("test-key", "test-secret"),
        };

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddHeadlessSms(setup =>
        {
            setup.UseAwsSns(awsOptions);
            setup.AddNamed("otp", i => i.UseAwsSns(awsOptions));
        });

        using var provider = services.BuildServiceProvider();
        var monitor = provider.GetRequiredService<IOptionsMonitor<AwsSnsSmsOptions>>();

        var defaultOptions = monitor.CurrentValue;
        defaultOptions.SenderId.Should().Be("DEFAULT-APP");
        defaultOptions.MaxPrice.Should().Be(0.25m);

        var otpOptions = monitor.Get("otp");
        otpOptions.SenderId.Should().Be("OTP-APP");
        otpOptions.MaxPrice.Should().BeNull();

        provider.GetRequiredService<ISmsSender>().Should().BeOfType<AwsSnsSmsSender>();
        provider.GetRequiredKeyedService<ISmsSender>("otp").Should().BeOfType<AwsSnsSmsSender>();
    }

    [Fact]
    public void should_report_configuration_key_when_parameterless_default_or_named_aws_sns_options_are_invalid()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Headless:Sms:Aws:MaxPrice"] = "0.05",
                    ["Headless:Sms:Aws:otp:MaxPrice"] = "0.10",
                }
            )
            .Build();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddHeadlessSms(static setup =>
        {
            setup.UseAwsSns();
            setup.AddNamed("otp", static i => i.UseAwsSns());
        });

        using var provider = services.BuildServiceProvider();
        var monitor = provider.GetRequiredService<IOptionsMonitor<AwsSnsSmsOptions>>();

        var defaultAct = () => monitor.CurrentValue;
        defaultAct
            .Should()
            .Throw<OptionsValidationException>()
            .Which.Failures.Should()
            .Contain(static failure => failure.Contains("Headless:Sms:Aws:SenderId", StringComparison.Ordinal));

        var namedAct = () => monitor.Get("otp");
        namedAct
            .Should()
            .Throw<OptionsValidationException>()
            .Which.Failures.Should()
            .Contain(static failure => failure.Contains("Headless:Sms:Aws:otp:SenderId", StringComparison.Ordinal));
    }
}
