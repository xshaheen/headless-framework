// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text.Json;
using Headless.PushNotifications;
using Headless.PushNotifications.Dev;
using Headless.Testing.Tests;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using NJsonSchema;

namespace Tests;

public sealed class DevPushNotificationConfigurationSchemaTests : TestBase
{
    [Fact]
    public async Task should_validate_dev_push_schema_contents_defaults_and_payloads()
    {
        DevPushNotificationOptions.SectionPath.Should().Be("Headless:PushNotifications:Dev");

        var schemaPath = Path.Combine(
            _FindRepoRoot(),
            "src",
            "Headless.PushNotifications.Dev",
            "ConfigurationSchema.json"
        );
        File.Exists(schemaPath).Should().BeTrue();

        var schemaJson = await File.ReadAllTextAsync(schemaPath, AbortToken);
        using var doc = JsonDocument.Parse(schemaJson);

        var props = doc
            .RootElement.GetProperty("properties")
            .GetProperty("Headless")
            .GetProperty("properties")
            .GetProperty("PushNotifications")
            .GetProperty("properties")
            .GetProperty("Dev")
            .GetProperty("properties");

        props.GetProperty("CaptureCapacity").GetProperty("default").GetInt32().Should().Be(500);

        foreach (var property in props.EnumerateObject())
        {
            property.Value.GetProperty("description").GetString().Should().NotBeNullOrWhiteSpace();
        }

        var schema = await JsonSchema.FromJsonAsync(schemaJson, AbortToken);

        schema
            .Validate("""{ "Headless": { "PushNotifications": { "Dev": { "CaptureCapacity": 250 } } } }""")
            .Should()
            .BeEmpty();
        schema
            .Validate("""{ "Headless": { "PushNotifications": { "Dev": { "ios": { "CaptureCapacity": 100 } } } } }""")
            .Should()
            .BeEmpty();
        schema
            .Validate("""{ "Headless": { "PushNotifications": { "Dev": { "CaptureCapacty": 100 } } } }""")
            .Should()
            .NotBeEmpty();
        schema
            .Validate("""{ "Headless": { "PushNotifications": { "Dev": { "ios": { "CaptureCapacty": 100 } } } } }""")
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
                    ["Headless:PushNotifications:Dev:CaptureCapacity"] = "42",
                }
            )
            .Build();

        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddHeadlessPushNotifications(static setup =>
        {
            setup.UseDevelopment();
            setup.AddNamed("ios", static i => i.UseDevelopment());
        });

        using var provider = services.BuildServiceProvider();
        var monitor = provider.GetRequiredService<IOptionsMonitor<DevPushNotificationOptions>>();

        monitor.CurrentValue.CaptureCapacity.Should().Be(42);
        monitor.Get("ios").CaptureCapacity.Should().Be(500);
    }

    [Fact]
    public void should_report_configuration_key_when_parameterless_default_or_named_dev_push_options_are_invalid()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Headless:PushNotifications:Dev:CaptureCapacity"] = "0",
                    ["Headless:PushNotifications:Dev:ios:CaptureCapacity"] = "-1",
                }
            )
            .Build();

        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddHeadlessPushNotifications(static setup =>
        {
            setup.UseDevelopment();
            setup.AddNamed("ios", static i => i.UseDevelopment());
        });

        using var provider = services.BuildServiceProvider();
        var monitor = provider.GetRequiredService<IOptionsMonitor<DevPushNotificationOptions>>();

        var defaultAct = () => monitor.CurrentValue;
        defaultAct
            .Should()
            .Throw<OptionsValidationException>()
            .Which.Failures.Should()
            .Contain(static failure =>
                failure.Contains("Headless:PushNotifications:Dev:CaptureCapacity", StringComparison.Ordinal)
            );

        var namedAct = () => monitor.Get("ios");
        namedAct
            .Should()
            .Throw<OptionsValidationException>()
            .Which.Failures.Should()
            .Contain(static failure =>
                failure.Contains("Headless:PushNotifications:Dev:ios:CaptureCapacity", StringComparison.Ordinal)
            );
    }

    [Fact]
    public void should_reload_dev_push_options_when_configuration_reloads()
    {
        var values = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["Headless:PushNotifications:Dev:CaptureCapacity"] = "10",
            ["Headless:PushNotifications:Dev:ios:CaptureCapacity"] = "20",
        };
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(values).Build();

        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddHeadlessPushNotifications(static setup =>
        {
            setup.UseDevelopment();
            setup.AddNamed("ios", static i => i.UseDevelopment());
        });

        using var provider = services.BuildServiceProvider();
        var monitor = provider.GetRequiredService<IOptionsMonitor<DevPushNotificationOptions>>();

        monitor.CurrentValue.CaptureCapacity.Should().Be(10);
        monitor.Get("ios").CaptureCapacity.Should().Be(20);

        configuration["Headless:PushNotifications:Dev:CaptureCapacity"] = "75";
        configuration["Headless:PushNotifications:Dev:ios:CaptureCapacity"] = "90";
        configuration.Reload();

        monitor.CurrentValue.CaptureCapacity.Should().Be(75);
        monitor.Get("ios").CaptureCapacity.Should().Be(90);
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
