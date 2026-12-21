// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text.Json;
using Headless.Emails;
using Headless.Emails.Azure;
using Headless.Testing.Tests;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using NJsonSchema;

namespace Tests;

public sealed class AzureConfigurationSchemaTests : TestBase
{
    private static readonly string _DefaultConnectionString =
        $"endpoint=https://default.communication.azure.com/;accesskey={Convert.ToBase64String("fake-default-key"u8)}";

    private static readonly string _AlertsConnectionString =
        $"endpoint=https://alerts.communication.azure.com/;accesskey={Convert.ToBase64String("fake-alerts-key"u8)}";

    [Fact]
    public async Task should_validate_azure_email_schema_contents_and_payloads()
    {
        AzureCommunicationEmailOptions.SectionPath.Should().Be("Headless:Emails:Azure");

        var schemaPath = Path.Combine(_FindRepoRoot(), "src", "Headless.Emails.Azure", "ConfigurationSchema.json");
        File.Exists(schemaPath).Should().BeTrue();

        var schemaJson = await File.ReadAllTextAsync(schemaPath, AbortToken);
        using var doc = JsonDocument.Parse(schemaJson);

        var props = doc
            .RootElement.GetProperty("properties")
            .GetProperty("Headless")
            .GetProperty("properties")
            .GetProperty("Emails")
            .GetProperty("properties")
            .GetProperty("Azure")
            .GetProperty("properties");

        // Runtime-only TokenCredential cannot be bound from JSON and must be omitted.
        props.TryGetProperty("TokenCredential", out _).Should().BeFalse();
        props.TryGetProperty("ConnectionString", out _).Should().BeTrue();
        props.TryGetProperty("Endpoint", out _).Should().BeTrue();
        props.TryGetProperty("AccessKey", out _).Should().BeTrue();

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
                      "Azure": {
                        "ConnectionString": "endpoint=https://default.communication.azure.com/;accesskey=fake"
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
                      "Azure": {
                        "alerts": {
                          "Endpoint": "https://alerts.communication.azure.com/",
                          "AccessKey": "fake-key"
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
                      "Azure": {
                        "Endpont": "https://typo.communication.azure.com/"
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
                      "Azure": {
                        "alerts": {
                          "Endpont": "https://typo.communication.azure.com/"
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
    public void should_bind_default_and_named_sections_via_parameterless_use_azure_without_inheriting_defaults()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Headless:Emails:Azure:ConnectionString"] = _DefaultConnectionString,
                    ["Headless:Emails:Azure:alerts:Endpoint"] = "https://alerts.communication.azure.com/",
                    ["Headless:Emails:Azure:alerts:AccessKey"] = Convert.ToBase64String("fake-access-key"u8),
                }
            )
            .Build();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddHeadlessEmails(static setup =>
        {
            setup.UseAzure();
            setup.AddNamed("alerts", static i => i.UseAzure());
        });

        using var provider = services.BuildServiceProvider();
        var monitor = provider.GetRequiredService<IOptionsMonitor<AzureCommunicationEmailOptions>>();

        var defaultOptions = monitor.CurrentValue;
        defaultOptions.ConnectionString.Should().Be(_DefaultConnectionString);
        defaultOptions.Endpoint.Should().BeNull();

        var alertsOptions = monitor.Get("alerts");
        alertsOptions.ConnectionString.Should().BeNull();
        alertsOptions.Endpoint.Should().Be(new Uri("https://alerts.communication.azure.com/"));
        alertsOptions.AccessKey.Should().Be(Convert.ToBase64String("fake-access-key"u8));

        provider.GetRequiredService<IEmailSender>().Should().BeOfType<AzureCommunicationEmailSender>();
        provider.GetRequiredKeyedService<IEmailSender>("alerts").Should().BeOfType<AzureCommunicationEmailSender>();
    }

    [Fact]
    public void should_report_configuration_section_when_parameterless_default_or_named_azure_options_are_invalid()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Headless:Emails:Azure:alerts:ConnectionString"] = _AlertsConnectionString,
                    ["Headless:Emails:Azure:alerts:Endpoint"] = "https://alerts.communication.azure.com/",
                    ["Headless:Emails:Azure:alerts:AccessKey"] = Convert.ToBase64String("fake-access-key"u8),
                }
            )
            .Build();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddHeadlessEmails(static setup =>
        {
            setup.UseAzure();
            setup.AddNamed("alerts", static i => i.UseAzure());
        });

        using var provider = services.BuildServiceProvider();
        var monitor = provider.GetRequiredService<IOptionsMonitor<AzureCommunicationEmailOptions>>();

        var defaultAct = () => monitor.CurrentValue;
        defaultAct
            .Should()
            .Throw<OptionsValidationException>()
            .Which.Failures.Should()
            .Contain(static failure => failure.Contains("Headless:Emails:Azure", StringComparison.Ordinal));

        var namedAct = () => monitor.Get("alerts");
        namedAct
            .Should()
            .Throw<OptionsValidationException>()
            .Which.Failures.Should()
            .Contain(static failure => failure.Contains("Headless:Emails:Azure:alerts", StringComparison.Ordinal));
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
