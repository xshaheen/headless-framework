// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text.Json;
using Headless.Emails;
using Headless.Emails.Resend;
using Headless.Testing.Tests;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using NJsonSchema;

namespace Tests;

public sealed class ResendConfigurationSchemaTests : TestBase
{
    [Fact]
    public async Task should_validate_resend_email_schema_contents_and_payloads()
    {
        ResendEmailOptions.SectionPath.Should().Be("Headless:Emails:Resend");

        var schemaPath = Path.Combine(_FindRepoRoot(), "src", "Headless.Emails.Resend", "ConfigurationSchema.json");
        File.Exists(schemaPath).Should().BeTrue();

        var schemaJson = await File.ReadAllTextAsync(schemaPath, AbortToken);
        using var doc = JsonDocument.Parse(schemaJson);

        var props = doc
            .RootElement.GetProperty("properties")
            .GetProperty("Headless")
            .GetProperty("properties")
            .GetProperty("Emails")
            .GetProperty("properties")
            .GetProperty("Resend")
            .GetProperty("properties");

        props.TryGetProperty("ApiKey", out _).Should().BeTrue();
        props.TryGetProperty("BaseUrl", out _).Should().BeTrue();

        foreach (var property in props.EnumerateObject())
        {
            property.Value.GetProperty("description").GetString().Should().NotBeNullOrWhiteSpace();
        }

        var schema = await JsonSchema.FromJsonAsync(schemaJson, AbortToken);

        schema
            .Validate(
                """
                {
                  "Headless": {
                    "Emails": {
                      "Resend": {
                        "ApiKey": "fake-test-key",
                        "BaseUrl": "https://api.resend.com"
                      }
                    }
                  }
                }
                """
            )
            .Should()
            .BeEmpty();

        schema
            .Validate(
                """
                {
                  "Headless": {
                    "Emails": {
                      "Resend": {
                        "transactional": {
                          "ApiKey": "fake-transactional-key"
                        }
                      }
                    }
                  }
                }
                """
            )
            .Should()
            .BeEmpty();

        schema
            .Validate(
                """
                {
                  "Headless": {
                    "Emails": {
                      "Resend": {
                        "ApiKy": "fake-typo"
                      }
                    }
                  }
                }
                """
            )
            .Should()
            .NotBeEmpty();

        schema
            .Validate(
                """
                {
                  "Headless": {
                    "Emails": {
                      "Resend": {
                        "transactional": {
                          "ApiKy": "fake-typo"
                        }
                      }
                    }
                  }
                }
                """
            )
            .Should()
            .NotBeEmpty();
    }

    [Fact]
    public void should_bind_default_and_named_sections_via_parameterless_use_resend_without_inheriting_defaults()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Headless:Emails:Resend:ApiKey"] = "fake-default",
                    ["Headless:Emails:Resend:BaseUrl"] = "https://default.resend.example",
                    ["Headless:Emails:Resend:alerts:ApiKey"] = "fake-alerts",
                }
            )
            .Build();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddHeadlessEmails(static setup =>
        {
            setup.UseResend();
            setup.AddNamed("alerts", static i => i.UseResend());
        });

        using var provider = services.BuildServiceProvider();
        var monitor = provider.GetRequiredService<IOptionsMonitor<ResendEmailOptions>>();

        var defaultOptions = monitor.CurrentValue;
        defaultOptions.ApiKey.Should().Be("fake-default");
        defaultOptions.BaseUrl.Should().Be("https://default.resend.example");

        var alertsOptions = monitor.Get("alerts");
        alertsOptions.ApiKey.Should().Be("fake-alerts");
        alertsOptions.BaseUrl.Should().Be("https://api.resend.com");

        provider.GetRequiredService<IEmailSender>().Should().BeOfType<ResendEmailSender>();
        provider.GetRequiredService<IBatchEmailSender>().Should().BeSameAs(provider.GetRequiredService<IEmailSender>());
        provider.GetRequiredKeyedService<IEmailSender>("alerts").Should().BeOfType<ResendEmailSender>();
        provider
            .GetRequiredKeyedService<IBatchEmailSender>("alerts")
            .Should()
            .BeSameAs(provider.GetRequiredKeyedService<IEmailSender>("alerts"));
    }

    [Fact]
    public void should_report_configuration_section_when_parameterless_default_or_named_resend_options_are_invalid()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Headless:Emails:Resend:alerts:BaseUrl"] = "http://insecure.example.com",
                }
            )
            .Build();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddHeadlessEmails(static setup =>
        {
            setup.UseResend();
            setup.AddNamed("alerts", static i => i.UseResend());
        });

        using var provider = services.BuildServiceProvider();
        var monitor = provider.GetRequiredService<IOptionsMonitor<ResendEmailOptions>>();

        var defaultAct = () => monitor.CurrentValue;
        defaultAct
            .Should()
            .Throw<OptionsValidationException>()
            .Which.Failures.Should()
            .Contain(static failure => failure.Contains("Headless:Emails:Resend", StringComparison.Ordinal));

        var namedAct = () => monitor.Get("alerts");
        namedAct
            .Should()
            .Throw<OptionsValidationException>()
            .Which.Failures.Should()
            .Contain(static failure => failure.Contains("Headless:Emails:Resend:alerts", StringComparison.Ordinal));
    }

    private static string _FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);

        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "headless-framework.slnx")))
            {
                return dir.FullName;
            }

            dir = dir.Parent;
        }

        throw new DirectoryNotFoundException($"Could not locate repository root above '{AppContext.BaseDirectory}'.");
    }
}
