// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text.Json;
using Headless.Messaging;
using Headless.Messaging.AzureServiceBus;
using Headless.Testing.Tests;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using NJsonSchema;

namespace Tests;

public sealed class AzureServiceBusConfigurationSchemaTests : TestBase
{
    [Fact]
    public async Task should_validate_azure_service_bus_schema_contents_defaults_and_payloads()
    {
        AzureServiceBusMessagingOptions.SectionPath.Should().Be("Headless:Messaging:AzureServiceBus");

        var schemaPath = Path.Combine(
            _FindRepoRoot(),
            "src",
            "Headless.Messaging.AzureServiceBus",
            "ConfigurationSchema.json"
        );
        File.Exists(schemaPath).Should().BeTrue();

        var schemaJson = await File.ReadAllTextAsync(schemaPath, AbortToken);
        using var doc = JsonDocument.Parse(schemaJson);

        var props = doc
            .RootElement.GetProperty("properties")
            .GetProperty("Headless")
            .GetProperty("properties")
            .GetProperty("Messaging")
            .GetProperty("properties")
            .GetProperty("AzureServiceBus")
            .GetProperty("properties");

        props.TryGetProperty("ClientOptions", out _).Should().BeFalse();
        props.TryGetProperty("TokenCredential", out _).Should().BeFalse();
        props.TryGetProperty("CustomHeadersBuilder", out _).Should().BeFalse();
        props.TryGetProperty("SqlFilters", out _).Should().BeFalse();

        props.GetProperty("TopicPath").GetProperty("default").GetString().Should().Be("messaging");
        props.GetProperty("SubscriptionMaxDeliveryCount").GetProperty("default").GetInt32().Should().Be(10);
        props.GetProperty("SubscriptionMessageLockDuration").GetProperty("default").GetString().Should().Be("00:01:00");
        props.GetProperty("MaxAutoLockRenewalDuration").GetProperty("default").GetString().Should().Be("00:05:00");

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
                    "Messaging": {
                      "AzureServiceBus": {
                        "ConnectionString": "Endpoint=sb://ns.servicebus.windows.net/;SharedAccessKeyName=k;SharedAccessKey=v",
                        "TopicPath": "orders",
                        "EnableSessions": true,
                        "PrefetchCount": 20,
                        "DefaultCorrelationHeaders": {
                          "env": "staging"
                        }
                      }
                    }
                  }
                }
                """
            )
            .Should()
            .BeEmpty();

        // The emitted defaults are TimeSpan.MaxValue, so writing them out explicitly must stay valid.
        schema
            .Validate(
                """
                {
                  "Headless": {
                    "Messaging": {
                      "AzureServiceBus": {
                        "SubscriptionAutoDeleteOnIdle": "10675199.02:48:05.4775807",
                        "SubscriptionDefaultMessageTimeToLive": "10675199.02:48:05.4775807"
                      }
                    }
                  }
                }
                """
            )
            .Should()
            .BeEmpty();

        schema
            .Validate("""{ "Headless": { "Messaging": { "AzureServiceBus": { "TopicPathh": "orders" } } } }""")
            .Should()
            .NotBeEmpty();

        schema
            .Validate(
                """{ "Headless": { "Messaging": { "AzureServiceBus": { "SubscriptionMessageLockDuration": "not-a-timespan" } } } }"""
            )
            .Should()
            .NotBeEmpty();
    }

    [Fact]
    public async Task should_bind_azure_service_bus_options_and_report_key_aware_validation_errors_with_parameterless_overload()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Headless:Messaging:AzureServiceBus:ConnectionString"] =
                        "Endpoint=sb://ns.servicebus.windows.net/;SharedAccessKeyName=k;SharedAccessKey=v",
                    ["Headless:Messaging:AzureServiceBus:TopicPath"] = "orders",
                    ["Headless:Messaging:AzureServiceBus:PrefetchCount"] = "16",
                }
            )
            .Build();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddHeadlessMessaging(setup =>
        {
            setup.UseInMemoryStorage();
            setup.UseAzureServiceBus();
        });

        await using var provider = services.BuildServiceProvider();
        var options = provider.GetRequiredService<IOptions<AzureServiceBusMessagingOptions>>().Value;

        options.TopicPath.Should().Be("orders");
        options.PrefetchCount.Should().Be(16);

        var invalidConfiguration = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Headless:Messaging:AzureServiceBus:ConnectionString"] =
                        "Endpoint=sb://ns.servicebus.windows.net/;SharedAccessKeyName=k;SharedAccessKey=v",
                    ["Headless:Messaging:AzureServiceBus:PrefetchCount"] = "-1",
                }
            )
            .Build();

        var invalidServices = new ServiceCollection();
        invalidServices.AddLogging();
        invalidServices.AddSingleton<IConfiguration>(invalidConfiguration);
        invalidServices.AddHeadlessMessaging(setup =>
        {
            setup.UseInMemoryStorage();
            setup.UseAzureServiceBus();
        });

        await using var invalidProvider = invalidServices.BuildServiceProvider();
        var act = () => invalidProvider.GetRequiredService<IOptions<AzureServiceBusMessagingOptions>>().Value;

        act.Should()
            .Throw<OptionsValidationException>()
            .WithMessage("*Headless:Messaging:AzureServiceBus:PrefetchCount*");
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
