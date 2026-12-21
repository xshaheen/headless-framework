// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text.Json;
using Headless.Messaging;
using Headless.Messaging.Kafka;
using Headless.Testing.Tests;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using NJsonSchema;

namespace Tests;

public sealed class KafkaConfigurationSchemaTests : TestBase
{
    [Fact]
    public async Task should_validate_kafka_schema_contents_defaults_and_payloads()
    {
        KafkaMessagingOptions.SectionPath.Should().Be("Headless:Messaging:Kafka");

        var schemaPath = Path.Combine(_FindRepoRoot(), "src", "Headless.Messaging.Kafka", "ConfigurationSchema.json");
        File.Exists(schemaPath).Should().BeTrue();

        var schemaJson = await File.ReadAllTextAsync(schemaPath, AbortToken);
        using var doc = JsonDocument.Parse(schemaJson);

        var props = doc
            .RootElement.GetProperty("properties")
            .GetProperty("Headless")
            .GetProperty("properties")
            .GetProperty("Messaging")
            .GetProperty("properties")
            .GetProperty("Kafka")
            .GetProperty("properties");

        props.TryGetProperty("CustomHeadersBuilder", out _).Should().BeFalse();
        props.GetProperty("MaxDeliveryCount").GetProperty("default").GetInt32().Should().Be(10);

        var topicProps = props.GetProperty("TopicOptions").GetProperty("properties");
        topicProps.GetProperty("NumPartitions").GetProperty("default").GetInt32().Should().Be(-1);
        topicProps.GetProperty("ReplicationFactor").GetProperty("default").GetInt32().Should().Be(-1);

        foreach (var property in props.EnumerateObject())
        {
            property.Value.GetProperty("description").GetString().Should().NotBeNullOrWhiteSpace();
        }

        foreach (var property in topicProps.EnumerateObject())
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
                      "Kafka": {
                        "Servers": "localhost:9092",
                        "MaxDeliveryCount": 5,
                        "MainConfig": {
                          "statistics.interval.ms": "15000"
                        },
                        "TopicOptions": {
                          "NumPartitions": 6,
                          "ReplicationFactor": 3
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
            .Validate("""{ "Headless": { "Messaging": { "Kafka": { "Serverss": "localhost:9092" } } } }""")
            .Should()
            .NotBeEmpty();

        schema
            .Validate("""{ "Headless": { "Messaging": { "Kafka": { "MaxDeliveryCount": "ten" } } } }""")
            .Should()
            .NotBeEmpty();
    }

    [Fact]
    public async Task should_bind_kafka_options_and_report_key_aware_validation_errors_with_parameterless_overload()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Headless:Messaging:Kafka:Servers"] = "broker1:9092,broker2:9092",
                    ["Headless:Messaging:Kafka:MaxDeliveryCount"] = "7",
                    ["Headless:Messaging:Kafka:TopicOptions:NumPartitions"] = "6",
                }
            )
            .Build();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddHeadlessMessaging(setup => setup.UseKafka());

        await using var provider = services.BuildServiceProvider();
        var options = provider.GetRequiredService<IOptions<KafkaMessagingOptions>>().Value;

        options.Servers.Should().Be("broker1:9092,broker2:9092");
        options.MaxDeliveryCount.Should().Be(7);
        options.TopicOptions.NumPartitions.Should().Be(6);

        var invalidConfiguration = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Headless:Messaging:Kafka:Servers"] = "",
                    ["Headless:Messaging:Kafka:MaxDeliveryCount"] = "0",
                }
            )
            .Build();

        var invalidServices = new ServiceCollection();
        invalidServices.AddLogging();
        invalidServices.AddSingleton<IConfiguration>(invalidConfiguration);
        invalidServices.AddHeadlessMessaging(setup => setup.UseKafka());

        await using var invalidProvider = invalidServices.BuildServiceProvider();
        var act = () => invalidProvider.GetRequiredService<IOptions<KafkaMessagingOptions>>().Value;

        act.Should()
            .Throw<OptionsValidationException>()
            .WithMessage("*Headless:Messaging:Kafka:Servers*")
            .WithMessage("*Headless:Messaging:Kafka:MaxDeliveryCount*");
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
