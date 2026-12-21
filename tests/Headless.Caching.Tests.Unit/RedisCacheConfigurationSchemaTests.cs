// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text.Json;
using Headless.Caching;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using NJsonSchema;
using StackExchange.Redis;

namespace Tests;

public sealed class RedisCacheConfigurationSchemaTests
{
    [Fact]
    public async Task should_validate_redis_cache_schema_contents_defaults_and_payloads()
    {
        RedisCacheOptions.SectionPath.Should().Be("Headless:Caching:Redis");

        var schemaPath = Path.Combine(_FindRepoRoot(), "src", "Headless.Caching.Redis", "ConfigurationSchema.json");
        File.Exists(schemaPath).Should().BeTrue();

        var schemaJson = await File.ReadAllTextAsync(schemaPath, TestContext.Current.CancellationToken);
        using var doc = JsonDocument.Parse(schemaJson);

        var props = doc
            .RootElement.GetProperty("properties")
            .GetProperty("Headless")
            .GetProperty("properties")
            .GetProperty("Caching")
            .GetProperty("properties")
            .GetProperty("Redis")
            .GetProperty("properties");

        props.TryGetProperty("ConnectionMultiplexer", out _).Should().BeFalse();
        props.GetProperty("ReadMode").GetProperty("default").GetString().Should().Be("None");
        props.GetProperty("TagMarkerRefreshWindow").GetProperty("default").GetString().Should().Be("00:00:02");
        foreach (var property in props.EnumerateObject())
        {
            property.Value.GetProperty("description").GetString().Should().NotBeNullOrWhiteSpace();
        }

        var schema = await JsonSchema.FromJsonAsync(schemaJson, TestContext.Current.CancellationToken);

        schema
            .Validate(
                """
                {
                  "Headless": {
                    "Caching": {
                      "Redis": {
                        "KeyPrefix": "app:",
                        "ReadMode": "PreferReplica",
                        "TagMarkerRefreshWindow": "00:00:05",
                        "sessions": {
                          "KeyPrefix": "sessions:",
                          "ReadMode": "PreferMaster"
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
            .Validate("""{ "Headless": { "Caching": { "Redis": { "KeyPrefixx": "app:" } } } }""")
            .Should()
            .NotBeEmpty();

        schema
            .Validate("""{ "Headless": { "Caching": { "Redis": { "sessions": { "KeyPrefixx": "app:" } } } } }""")
            .Should()
            .NotBeEmpty();

        schema
            .Validate("""{ "Headless": { "Caching": { "Redis": { "ReadMode": "InvalidFlag" } } } }""")
            .Should()
            .NotBeEmpty();
    }

    [Fact]
    public void should_bind_default_tier_and_named_sections_via_parameterless_overloads_without_inheriting_defaults()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Headless:Caching:Redis:KeyPrefix"] = "default:",
                    ["Headless:Caching:Redis:ReadMode"] = "PreferReplica",
                    ["Headless:Caching:Redis:TagMarkerRefreshWindow"] = "00:00:05",
                    ["Headless:Caching:Redis:sessions:KeyPrefix"] = "sessions:",
                }
            )
            .Build();

        var multiplexer = Substitute.For<IConnectionMultiplexer>();
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddSingleton(multiplexer);
        services.AddHeadlessCaching(static setup =>
        {
            setup.UseRedis();
            setup.AddNamed("sessions", static i => i.UseRedis());
        });

        using var provider = services.BuildServiceProvider();
        var monitor = provider.GetRequiredService<IOptionsMonitor<RedisCacheOptions>>();

        var defaultOptions = monitor.CurrentValue;
        defaultOptions.ConnectionMultiplexer.Should().BeSameAs(multiplexer);
        defaultOptions.KeyPrefix.Should().Be("default:");
        defaultOptions.ReadMode.Should().Be(CommandFlags.PreferReplica);
        defaultOptions.TagMarkerRefreshWindow.Should().Be(TimeSpan.FromSeconds(5));

        var namedOptions = monitor.Get("sessions");
        namedOptions.ConnectionMultiplexer.Should().BeSameAs(multiplexer);
        namedOptions.KeyPrefix.Should().Be("sessions:");
        namedOptions.ReadMode.Should().Be(CommandFlags.None);
        namedOptions.TagMarkerRefreshWindow.Should().Be(TimeSpan.FromSeconds(2));

        var tierServices = new ServiceCollection();
        tierServices.AddSingleton<IConfiguration>(configuration);
        tierServices.AddSingleton(multiplexer);
        tierServices.AddHeadlessCaching(static setup =>
        {
            setup.AddRedisTier();
            setup.RegisterDefaultProvider(CacheConstants.HybridCacheProvider, static _ => { });
        });

        using var tierProvider = tierServices.BuildServiceProvider();
        tierProvider.GetRequiredService<IOptions<RedisCacheOptions>>().Value.KeyPrefix.Should().Be("default:");
    }

    [Fact]
    public void should_report_configuration_key_when_parameterless_redis_cache_options_are_invalid()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Headless:Caching:Redis:TagMarkerRefreshWindow"] = "00:00:00",
                    ["Headless:Caching:Redis:sessions:TagMarkerRefreshWindow"] = "00:00:00",
                }
            )
            .Build();

        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddSingleton(Substitute.For<IConnectionMultiplexer>());
        services.AddHeadlessCaching(static setup =>
        {
            setup.UseRedis();
            setup.AddNamed("sessions", static i => i.UseRedis());
        });

        using var provider = services.BuildServiceProvider();
        var monitor = provider.GetRequiredService<IOptionsMonitor<RedisCacheOptions>>();

        var defaultAct = () => monitor.CurrentValue;
        defaultAct
            .Should()
            .Throw<OptionsValidationException>()
            .Which.Failures.Should()
            .Contain(static failure =>
                failure.Contains("Headless:Caching:Redis:TagMarkerRefreshWindow", StringComparison.Ordinal)
            );

        var namedAct = () => monitor.Get("sessions");
        namedAct
            .Should()
            .Throw<OptionsValidationException>()
            .Which.Failures.Should()
            .Contain(static failure =>
                failure.Contains("Headless:Caching:Redis:sessions:TagMarkerRefreshWindow", StringComparison.Ordinal)
            );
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
