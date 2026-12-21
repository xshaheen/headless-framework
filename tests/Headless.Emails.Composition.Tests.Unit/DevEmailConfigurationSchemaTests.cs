// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text.Json;
using Headless.Emails;
using Headless.Emails.Dev;
using Headless.Testing.Tests;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using NJsonSchema;

namespace Tests;

public sealed class DevEmailConfigurationSchemaTests : TestBase
{
    [Fact]
    public async Task should_validate_dev_email_schema_contents_defaults_and_payloads()
    {
        DevEmailOptions.SectionPath.Should().Be("Headless:Emails:Dev");

        var schemaPath = Path.Combine(_FindRepoRoot(), "src", "Headless.Emails.Dev", "ConfigurationSchema.json");
        File.Exists(schemaPath).Should().BeTrue();

        var schemaJson = await File.ReadAllTextAsync(schemaPath, AbortToken);
        using var doc = JsonDocument.Parse(schemaJson);

        var props = doc
            .RootElement.GetProperty("properties")
            .GetProperty("Headless")
            .GetProperty("properties")
            .GetProperty("Emails")
            .GetProperty("properties")
            .GetProperty("Dev")
            .GetProperty("properties");

        props.GetProperty("CaptureCapacity").GetProperty("default").GetInt32().Should().Be(500);
        props.GetProperty("MaxCapturedAttachmentBytes").GetProperty("default").GetInt32().Should().Be(0);
        props.TryGetProperty("FilePath", out _).Should().BeTrue();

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
                      "Dev": {
                        "FilePath": "emails.txt",
                        "CaptureCapacity": 250,
                        "MaxCapturedAttachmentBytes": 4096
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
                      "Dev": {
                        "audit": {
                          "CaptureCapacity": 100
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
                      "Dev": {
                        "CaptureCapacty": 100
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
                      "Dev": {
                        "audit": {
                          "CaptureCapacty": 100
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
    public void should_bind_default_and_named_sections_via_parameterless_use_development_without_inheriting_defaults()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Headless:Emails:Dev:CaptureCapacity"] = "42",
                    ["Headless:Emails:Dev:MaxCapturedAttachmentBytes"] = "2048",
                    ["Headless:Emails:Dev:audit:FilePath"] = "audit.txt",
                }
            )
            .Build();

        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddHeadlessEmails(static setup =>
        {
            setup.UseDevelopment();
            setup.AddNamed("audit", static i => i.UseDevelopment());
        });

        using var provider = services.BuildServiceProvider();
        var monitor = provider.GetRequiredService<IOptionsMonitor<DevEmailOptions>>();

        var defaultOptions = monitor.CurrentValue;
        defaultOptions.CaptureCapacity.Should().Be(42);
        defaultOptions.MaxCapturedAttachmentBytes.Should().Be(2048);
        defaultOptions.FilePath.Should().BeNull();

        var auditOptions = monitor.Get("audit");
        auditOptions.FilePath.Should().Be("audit.txt");
        auditOptions.CaptureCapacity.Should().Be(500);
        auditOptions.MaxCapturedAttachmentBytes.Should().Be(0);
    }

    [Fact]
    public void should_report_configuration_key_when_parameterless_default_or_named_dev_email_options_are_invalid()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Headless:Emails:Dev:CaptureCapacity"] = "0",
                    ["Headless:Emails:Dev:audit:CaptureCapacity"] = "-1",
                }
            )
            .Build();

        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddHeadlessEmails(static setup =>
        {
            setup.UseDevelopment();
            setup.AddNamed("audit", static i => i.UseDevelopment());
        });

        using var provider = services.BuildServiceProvider();
        var monitor = provider.GetRequiredService<IOptionsMonitor<DevEmailOptions>>();

        var defaultAct = () => monitor.CurrentValue;
        defaultAct
            .Should()
            .Throw<OptionsValidationException>()
            .Which.Failures.Should()
            .Contain(static failure =>
                failure.Contains("Headless:Emails:Dev:CaptureCapacity", StringComparison.Ordinal)
            );

        var namedAct = () => monitor.Get("audit");
        namedAct
            .Should()
            .Throw<OptionsValidationException>()
            .Which.Failures.Should()
            .Contain(static failure =>
                failure.Contains("Headless:Emails:Dev:audit:CaptureCapacity", StringComparison.Ordinal)
            );
    }

    [Fact]
    public void should_reload_dev_email_options_when_configuration_reloads()
    {
        var values = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["Headless:Emails:Dev:CaptureCapacity"] = "10",
            ["Headless:Emails:Dev:audit:CaptureCapacity"] = "20",
        };
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(values).Build();

        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddHeadlessEmails(static setup =>
        {
            setup.UseDevelopment();
            setup.AddNamed("audit", static i => i.UseDevelopment());
        });

        using var provider = services.BuildServiceProvider();
        var monitor = provider.GetRequiredService<IOptionsMonitor<DevEmailOptions>>();

        monitor.CurrentValue.CaptureCapacity.Should().Be(10);
        monitor.Get("audit").CaptureCapacity.Should().Be(20);

        configuration["Headless:Emails:Dev:CaptureCapacity"] = "75";
        configuration["Headless:Emails:Dev:audit:CaptureCapacity"] = "90";
        configuration.Reload();

        monitor.CurrentValue.CaptureCapacity.Should().Be(75);
        monitor.Get("audit").CaptureCapacity.Should().Be(90);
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
