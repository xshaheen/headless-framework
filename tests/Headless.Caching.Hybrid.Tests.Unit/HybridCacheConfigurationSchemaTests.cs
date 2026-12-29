// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text.Json;
using Headless.Caching;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using NJsonSchema;

namespace Tests;

public sealed class HybridCacheConfigurationSchemaTests
{
    [Fact]
    public async Task should_validate_hybrid_cache_schema_contents_defaults_and_payloads()
    {
        HybridCacheOptions.SectionPath.Should().Be("Headless:Caching:Hybrid");

        var schemaPath = RepositoryFiles.FullPath("src/Headless.Caching.Hybrid/ConfigurationSchema.json");
        File.Exists(schemaPath).Should().BeTrue();

        var schemaJson = await File.ReadAllTextAsync(schemaPath, TestContext.Current.CancellationToken);
        using var doc = JsonDocument.Parse(schemaJson);

        var props = doc
            .RootElement.GetProperty("properties")
            .GetProperty("Headless")
            .GetProperty("properties")
            .GetProperty("Caching")
            .GetProperty("properties")
            .GetProperty("Hybrid")
            .GetProperty("properties");

        props.GetProperty("DefaultLocalExpiration").GetProperty("default").GetString().Should().Be("00:05:00");
        props.GetProperty("AutoRecoveryMaxItems").GetProperty("default").GetInt32().Should().Be(128);
        props.GetProperty("AutoRecoveryMaxRetries").GetProperty("default").GetInt32().Should().Be(8);
        props.GetProperty("AutoRecoveryDelay").GetProperty("default").GetString().Should().Be("00:00:05");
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
                      "Hybrid": {
                        "DefaultLocalExpiration": "00:02:00",
                        "EnableAutoRecovery": true,
                        "hot": {
                          "LocalCacheName": "hot-l1",
                          "RemoteCacheName": "hot-l2"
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
            .Validate("""{ "Headless": { "Caching": { "Hybrid": { "EnableAutoRecoveryy": true } } } }""")
            .Should()
            .NotBeEmpty();

        schema
            .Validate("""{ "Headless": { "Caching": { "Hybrid": { "hot": { "EnableAutoRecoveryy": true } } } } }""")
            .Should()
            .NotBeEmpty();
    }

    [Fact]
    public void should_bind_default_and_named_sections_via_parameterless_use_hybrid_without_inheriting_defaults()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Headless:Caching:Hybrid:DefaultLocalExpiration"] = "00:03:00",
                    ["Headless:Caching:Hybrid:AutoRecoveryMaxItems"] = "256",
                    ["Headless:Caching:Hybrid:hot:DefaultLocalExpiration"] = "00:01:00",
                }
            )
            .Build();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddHeadlessCaching(static setup =>
        {
            setup.UseHybrid();
            setup.AddNamed("hot", static i => i.UseHybrid());
            setup.UseSingleInstanceBackplane();
        });

        using var provider = services.BuildServiceProvider();
        var monitor = provider.GetRequiredService<IOptionsMonitor<HybridCacheOptions>>();

        var defaultOptions = monitor.CurrentValue;
        defaultOptions.DefaultLocalExpiration.Should().Be(TimeSpan.FromMinutes(3));
        defaultOptions.AutoRecoveryMaxItems.Should().Be(256);

        var namedOptions = monitor.Get("hot");
        namedOptions.DefaultLocalExpiration.Should().Be(TimeSpan.FromMinutes(1));
        namedOptions.AutoRecoveryMaxItems.Should().Be(128);
        namedOptions.CacheName.Should().Be("hot");
    }

    [Fact]
    public void should_report_configuration_key_when_parameterless_hybrid_cache_options_are_invalid()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Headless:Caching:Hybrid:AutoRecoveryMaxItems"] = "0",
                    ["Headless:Caching:Hybrid:hot:AutoRecoveryMaxItems"] = "0",
                }
            )
            .Build();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddHeadlessCaching(static setup =>
        {
            setup.UseHybrid();
            setup.AddNamed("hot", static i => i.UseHybrid());
            setup.UseSingleInstanceBackplane();
        });

        using var provider = services.BuildServiceProvider();
        var monitor = provider.GetRequiredService<IOptionsMonitor<HybridCacheOptions>>();

        var defaultAct = () => monitor.CurrentValue;
        defaultAct
            .Should()
            .Throw<OptionsValidationException>()
            .Which.Failures.Should()
            .Contain(static failure =>
                failure.Contains("Headless:Caching:Hybrid:AutoRecoveryMaxItems", StringComparison.Ordinal)
            );

        var namedAct = () => monitor.Get("hot");
        namedAct
            .Should()
            .Throw<OptionsValidationException>()
            .Which.Failures.Should()
            .Contain(static failure =>
                failure.Contains("Headless:Caching:Hybrid:hot:AutoRecoveryMaxItems", StringComparison.Ordinal)
            );
    }

    [Fact]
    public void should_bind_instance_id_from_configuration_and_tolerate_missing_configuration()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Headless:Caching:Hybrid:InstanceId"] = "node-01",
                }
            )
            .Build();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddHeadlessCaching(static setup =>
        {
            setup.UseHybrid();
            setup.UseSingleInstanceBackplane();
        });

        using var provider = services.BuildServiceProvider();
        provider.GetRequiredService<IOptions<HybridCacheOptions>>().Value.InstanceId.Should().Be("node-01");

        var bareServices = new ServiceCollection();
        bareServices.AddLogging();
        bareServices.AddHeadlessCaching(static setup =>
        {
            setup.UseHybrid();
            setup.UseSingleInstanceBackplane();
        });

        using var bareProvider = bareServices.BuildServiceProvider();
        var bareOptions = bareProvider.GetRequiredService<IOptions<HybridCacheOptions>>().Value;
        bareOptions.DefaultLocalExpiration.Should().Be(TimeSpan.FromMinutes(5));
        bareOptions.InstanceId.Should().BeNull();
    }

    [Fact]
    public void should_reject_timer_and_timeout_durations_exceeding_max_timer_ceiling()
    {
        var validator = new HybridCacheOptionsValidator();
        var maxTimerDuration = TimeSpan.FromMilliseconds(uint.MaxValue - 1);
        var overCeiling = maxTimerDuration + TimeSpan.FromMilliseconds(1);

        validator.Validate(new HybridCacheOptions { AutoRecoveryDelay = overCeiling }).IsValid.Should().BeFalse();
        validator
            .Validate(new HybridCacheOptions { DistributedCacheSoftTimeout = overCeiling })
            .IsValid.Should()
            .BeFalse();
        validator
            .Validate(new HybridCacheOptions { DistributedCacheHardTimeout = overCeiling })
            .IsValid.Should()
            .BeFalse();

        validator
            .Validate(
                new HybridCacheOptions
                {
                    AutoRecoveryDelay = maxTimerDuration,
                    DistributedCacheSoftTimeout = maxTimerDuration - TimeSpan.FromMilliseconds(1),
                    DistributedCacheHardTimeout = maxTimerDuration,
                }
            )
            .IsValid.Should()
            .BeTrue();
    }
}
