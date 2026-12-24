// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text.Json;
using Headless.Messaging;
using Headless.Messaging.Redis;
using Headless.Testing.Tests;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using NJsonSchema;

namespace Tests;

public sealed class RedisConfigurationSchemaTests : TestBase
{
    [Fact]
    public async Task should_validate_redis_schema_contents_defaults_and_payloads()
    {
        RedisMessagingOptions.SectionPath.Should().Be("Headless:Messaging:Redis");

        var schemaPath = Path.Combine(_FindRepoRoot(), "src", "Headless.Messaging.Redis", "ConfigurationSchema.json");
        File.Exists(schemaPath).Should().BeTrue();

        var schemaJson = await File.ReadAllTextAsync(schemaPath, AbortToken);
        using var doc = JsonDocument.Parse(schemaJson);

        var props = doc
            .RootElement.GetProperty("properties")
            .GetProperty("Headless")
            .GetProperty("properties")
            .GetProperty("Messaging")
            .GetProperty("properties")
            .GetProperty("Redis")
            .GetProperty("properties");

        props.TryGetProperty("Configuration", out _).Should().BeFalse();
        props.TryGetProperty("ConnectionMultiplexer", out _).Should().BeFalse();
        props.TryGetProperty("CustomHeadersBuilder", out _).Should().BeFalse();
        props.TryGetProperty("OnConsumeError", out _).Should().BeFalse();

        props.GetProperty("StreamEntriesCount").GetProperty("default").GetInt32().Should().Be(100);
        props.GetProperty("PendingClaimMinIdleTime").GetProperty("default").GetString().Should().Be("00:01:00");
        props.GetProperty("MaxDeliveryCount").GetProperty("default").GetInt32().Should().Be(10);
        props.GetProperty("IdleConsumerDeleteAfter").GetProperty("default").GetString().Should().Be("01:00:00");
        props.GetProperty("StreamMaxAge").GetProperty("default").GetString().Should().Be("7.00:00:00");
        props.GetProperty("EveryInstanceStreamMaxAge").GetProperty("default").GetString().Should().Be("00:05:00");
        props.GetProperty("WakeConsumersOnPublish").GetProperty("default").GetBoolean().Should().BeTrue();
        props.GetProperty("ConnectionPoolSize").GetProperty("default").GetInt32().Should().Be(1);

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
                      "Redis": {
                        "StreamEntriesCount": 200,
                        "PendingClaimMinIdleTime": "00:02:00",
                        "WakeConsumersOnPublish": false,
                        "ConnectionPoolSize": 2
                      }
                    }
                  }
                }
                """
            )
            .Should()
            .BeEmpty();

        schema
            .Validate("""{ "Headless": { "Messaging": { "Redis": { "StreamEntriesCountt": 200 } } } }""")
            .Should()
            .NotBeEmpty();

        schema
            .Validate(
                """{ "Headless": { "Messaging": { "Redis": { "PendingClaimMinIdleTime": "not-a-timespan" } } } }"""
            )
            .Should()
            .NotBeEmpty();
    }

    [Fact]
    public async Task should_bind_redis_options_and_report_key_aware_validation_errors_with_parameterless_overload()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Headless:Messaging:Redis:StreamEntriesCount"] = "250",
                    ["Headless:Messaging:Redis:WakeConsumersOnPublish"] = "false",
                    ["Headless:Messaging:Redis:ConnectionPoolSize"] = "3",
                }
            )
            .Build();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddHeadlessMessaging(setup => setup.UseRedis());

        await using var provider = services.BuildServiceProvider();
        var options = provider.GetRequiredService<IOptions<RedisMessagingOptions>>().Value;

        options.StreamEntriesCount.Should().Be(250);
        options.WakeConsumersOnPublish.Should().BeFalse();
        options.ConnectionPoolSize.Should().Be(3);

        var invalidConfiguration = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Headless:Messaging:Redis:StreamEntriesCount"] = "0",
                }
            )
            .Build();

        var invalidServices = new ServiceCollection();
        invalidServices.AddLogging();
        invalidServices.AddSingleton<IConfiguration>(invalidConfiguration);
        invalidServices.AddHeadlessMessaging(setup => setup.UseRedis());

        await using var invalidProvider = invalidServices.BuildServiceProvider();
        var act = () => invalidProvider.GetRequiredService<IOptions<RedisMessagingOptions>>().Value;

        act.Should().Throw<OptionsValidationException>().WithMessage("*Headless:Messaging:Redis:StreamEntriesCount*");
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
