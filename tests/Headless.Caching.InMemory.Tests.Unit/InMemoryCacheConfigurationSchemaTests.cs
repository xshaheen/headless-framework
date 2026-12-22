// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text.Json;
using Headless.Caching;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using NJsonSchema;

namespace Tests;

public sealed class InMemoryCacheConfigurationSchemaTests
{
    [Fact]
    public async Task should_validate_in_memory_cache_schema_contents_defaults_and_payloads()
    {
        InMemoryCacheOptions.SectionPath.Should().Be("Headless:Caching:InMemory");

        var schemaPath = Path.Combine(_FindRepoRoot(), "src", "Headless.Caching.InMemory", "ConfigurationSchema.json");
        File.Exists(schemaPath).Should().BeTrue();

        var schemaJson = await File.ReadAllTextAsync(schemaPath, TestContext.Current.CancellationToken);
        using var doc = JsonDocument.Parse(schemaJson);

        var props = doc
            .RootElement.GetProperty("properties")
            .GetProperty("Headless")
            .GetProperty("properties")
            .GetProperty("Caching")
            .GetProperty("properties")
            .GetProperty("InMemory")
            .GetProperty("properties");

        props.TryGetProperty("SizeCalculator", out _).Should().BeFalse();
        props.GetProperty("MaxItems").GetProperty("default").GetInt32().Should().Be(10000);
        props.GetProperty("CloneValues").GetProperty("default").GetBoolean().Should().BeFalse();
        props.GetProperty("EvictionSampleSize").GetProperty("default").GetInt32().Should().Be(5);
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
                      "InMemory": {
                        "MaxItems": 2000,
                        "CloneValues": true,
                        "orders": {
                          "MaxItems": 500,
                          "CapacityPolicy": "RejectNewEntries"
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
            .Validate("""{ "Headless": { "Caching": { "InMemory": { "CapacityPolicy": "Reject" } } } }""")
            .Should()
            .NotBeEmpty();

        schema
            .Validate("""{ "Headless": { "Caching": { "InMemory": { "MaxItemss": 2000 } } } }""")
            .Should()
            .NotBeEmpty();

        schema
            .Validate("""{ "Headless": { "Caching": { "InMemory": { "orders": { "MaxItemss": 500 } } } } }""")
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
                    ["Headless:Caching:InMemory:MaxItems"] = "2500",
                    ["Headless:Caching:InMemory:CloneValues"] = "true",
                    ["Headless:Caching:InMemory:orders:MaxItems"] = "500",
                }
            )
            .Build();

        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddHeadlessCaching(static setup =>
        {
            setup.UseInMemory();
            setup.AddNamed("orders", static i => i.UseInMemory());
        });

        using var provider = services.BuildServiceProvider();
        var monitor = provider.GetRequiredService<IOptionsMonitor<InMemoryCacheOptions>>();

        monitor.CurrentValue.MaxItems.Should().Be(2500);
        monitor.CurrentValue.CloneValues.Should().BeTrue();
        monitor.Get("orders").MaxItems.Should().Be(500);
        monitor.Get("orders").CloneValues.Should().BeFalse();

        var tierServices = new ServiceCollection();
        tierServices.AddSingleton<IConfiguration>(configuration);
        tierServices.AddHeadlessCaching(static setup =>
        {
            setup.AddMemoryTier();
            setup.RegisterDefaultProvider(CacheConstants.HybridCacheProvider, static _ => { });
        });

        using var tierProvider = tierServices.BuildServiceProvider();
        tierProvider.GetRequiredService<IOptions<InMemoryCacheOptions>>().Value.MaxItems.Should().Be(2500);
    }

    [Fact]
    public void should_report_configuration_key_when_parameterless_in_memory_cache_options_are_invalid()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Headless:Caching:InMemory:MaxItems"] = "0",
                    ["Headless:Caching:InMemory:orders:MaxItems"] = "-1",
                }
            )
            .Build();

        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddHeadlessCaching(static setup =>
        {
            setup.UseInMemory();
            setup.AddNamed("orders", static i => i.UseInMemory());
        });

        using var provider = services.BuildServiceProvider();
        var monitor = provider.GetRequiredService<IOptionsMonitor<InMemoryCacheOptions>>();

        var defaultAct = () => monitor.CurrentValue;
        defaultAct
            .Should()
            .Throw<OptionsValidationException>()
            .Which.Failures.Should()
            .Contain(static failure =>
                failure.Contains("Headless:Caching:InMemory:MaxItems", StringComparison.Ordinal)
            );

        var namedAct = () => monitor.Get("orders");
        namedAct
            .Should()
            .Throw<OptionsValidationException>()
            .Which.Failures.Should()
            .Contain(static failure =>
                failure.Contains("Headless:Caching:InMemory:orders:MaxItems", StringComparison.Ordinal)
            );
    }

    [Fact]
    public void should_bind_max_memory_size_and_default_entry_options_from_configuration_and_tolerate_missing_configuration()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Headless:Caching:InMemory:MaxMemorySize"] = "1048576",
                    ["Headless:Caching:InMemory:DefaultEntryOptions:Duration"] = "00:10:00",
                    ["Headless:Caching:InMemory:DefaultEntryOptions:IsFailSafeEnabled"] = "true",
                }
            )
            .Build();

        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddHeadlessCaching(static setup => setup.UseInMemory());

        using var provider = services.BuildServiceProvider();
        var options = provider.GetRequiredService<IOptions<InMemoryCacheOptions>>().Value;
        options.MaxMemorySize.Should().Be(1_048_576);
        options.DefaultEntryOptions.Should().NotBeNull();
        options.DefaultEntryOptions!.Value.Duration.Should().Be(TimeSpan.FromMinutes(10));
        options.DefaultEntryOptions.Value.IsFailSafeEnabled.Should().BeTrue();

        var bareServices = new ServiceCollection();
        bareServices.AddHeadlessCaching(static setup => setup.UseInMemory());

        using var bareProvider = bareServices.BuildServiceProvider();
        bareProvider.GetRequiredService<IOptions<InMemoryCacheOptions>>().Value.MaxItems.Should().Be(10000);

        var bareTierServices = new ServiceCollection();
        bareTierServices.AddHeadlessCaching(static setup =>
        {
            setup.AddMemoryTier();
            setup.RegisterDefaultProvider(CacheConstants.HybridCacheProvider, static _ => { });
        });

        using var bareTierProvider = bareTierServices.BuildServiceProvider();
        bareTierProvider.GetRequiredService<IOptions<InMemoryCacheOptions>>().Value.MaxItems.Should().Be(10000);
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
