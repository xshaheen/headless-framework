// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text.Json;
using Headless.Caching;
using Headless.DistributedLocks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using NJsonSchema;

namespace Tests;

public sealed class CachingDistributedLocksConfigurationSchemaTests
{
    [Fact]
    public async Task should_validate_caching_distributed_locks_schema_contents_defaults_and_payloads()
    {
        CacheFactoryLockOptions.SectionPath.Should().Be("Headless:Caching:DistributedLocks");

        var schemaPath = Path.Combine(
            _FindRepoRoot(),
            "src",
            "Headless.Caching.DistributedLocks",
            "ConfigurationSchema.json"
        );
        File.Exists(schemaPath).Should().BeTrue();

        var schemaJson = await File.ReadAllTextAsync(schemaPath, TestContext.Current.CancellationToken);
        using var doc = JsonDocument.Parse(schemaJson);

        var props = doc
            .RootElement.GetProperty("properties")
            .GetProperty("Headless")
            .GetProperty("properties")
            .GetProperty("Caching")
            .GetProperty("properties")
            .GetProperty("DistributedLocks")
            .GetProperty("properties");

        props.GetProperty("ResourcePrefix").GetProperty("default").GetString().Should().Be("cache:factory:");
        foreach (var property in props.EnumerateObject())
        {
            property.Value.GetProperty("description").GetString().Should().NotBeNullOrWhiteSpace();
        }

        var schema = await JsonSchema.FromJsonAsync(schemaJson, TestContext.Current.CancellationToken);

        schema
            .Validate(
                """{ "Headless": { "Caching": { "DistributedLocks": { "ResourcePrefix": "app:lock:", "TimeUntilExpires": "00:01:00" } } } }"""
            )
            .Should()
            .BeEmpty();

        schema
            .Validate("""{ "Headless": { "Caching": { "DistributedLocks": { "ResourcePrefixx": "app:" } } } }""")
            .Should()
            .NotBeEmpty();
    }

    [Fact]
    public void should_bind_section_via_parameterless_use_distributed_factory_lock_and_report_key_on_invalid_config()
    {
        var validConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Headless:Caching:DistributedLocks:ResourcePrefix"] = "custom:lock:",
                    ["Headless:Caching:DistributedLocks:TimeUntilExpires"] = "00:02:00",
                }
            )
            .Build();

        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(validConfig);
        services.AddSingleton(Substitute.For<IDistributedLock>());
        services.AddHeadlessCaching(static setup =>
        {
            setup.RegisterDefaultProvider(CacheConstants.MemoryCacheProvider, static _ => { });
            setup.UseDistributedFactoryLock();
        });

        using var provider = services.BuildServiceProvider();
        var options = provider.GetRequiredService<CacheFactoryLockOptions>();
        options.ResourcePrefix.Should().Be("custom:lock:");
        options.TimeUntilExpires.Should().Be(TimeSpan.FromMinutes(2));

        var invalidConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Headless:Caching:DistributedLocks:ResourcePrefix"] = "",
                }
            )
            .Build();

        var invalidServices = new ServiceCollection();
        invalidServices.AddSingleton<IConfiguration>(invalidConfig);
        invalidServices.AddSingleton(Substitute.For<IDistributedLock>());
        invalidServices.AddHeadlessCaching(static setup =>
        {
            setup.RegisterDefaultProvider(CacheConstants.MemoryCacheProvider, static _ => { });
            setup.UseDistributedFactoryLock();
        });

        using var invalidProvider = invalidServices.BuildServiceProvider();
        var act = () => invalidProvider.GetRequiredService<IOptions<CacheFactoryLockOptions>>().Value;
        act.Should()
            .Throw<OptionsValidationException>()
            .Which.Failures.Should()
            .Contain(static failure =>
                failure.Contains("Headless:Caching:DistributedLocks:ResourcePrefix", StringComparison.Ordinal)
            );
    }

    [Fact]
    public void should_tolerate_missing_configuration_on_parameterless_use_distributed_factory_lock()
    {
        var services = new ServiceCollection();
        services.AddSingleton(Substitute.For<IDistributedLock>());
        services.AddHeadlessCaching(static setup =>
        {
            setup.RegisterDefaultProvider(CacheConstants.MemoryCacheProvider, static _ => { });
            setup.UseDistributedFactoryLock();
        });

        using var provider = services.BuildServiceProvider();
        provider.GetRequiredService<CacheFactoryLockOptions>().ResourcePrefix.Should().Be("cache:factory:");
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
