// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text.Json;
using Headless.Caching;
using Headless.Idempotency;
using Headless.Idempotency.Caching;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using NJsonSchema;

namespace Tests;

public sealed class CacheIdempotencyConfigurationSchemaTests
{
    private readonly string _repoRoot = _FindRepoRoot();

    [Fact]
    public async Task should_validate_cache_idempotency_schema_and_reject_unknown_keys()
    {
        CacheIdempotencyOptions.SectionPath.Should().Be("Headless:Idempotency:Caching");

        var schemaPath = Path.Combine(_repoRoot, "src", "Headless.Idempotency.Caching", "ConfigurationSchema.json");
        File.Exists(schemaPath).Should().BeTrue();

        var schemaJson = await File.ReadAllTextAsync(schemaPath, TestContext.Current.CancellationToken);
        using var doc = JsonDocument.Parse(schemaJson);

        var props = doc
            .RootElement.GetProperty("properties")
            .GetProperty("Headless")
            .GetProperty("properties")
            .GetProperty("Idempotency")
            .GetProperty("properties")
            .GetProperty("Caching")
            .GetProperty("properties");

        props.GetProperty("KeyPrefix").GetProperty("default").GetString().Should().Be("headless:idempotency:");

        foreach (var property in props.EnumerateObject())
        {
            property.Value.GetProperty("description").GetString().Should().NotBeNullOrWhiteSpace(property.Name);
        }

        var schema = await JsonSchema.FromJsonAsync(schemaJson, TestContext.Current.CancellationToken);

        schema
            .Validate(
                """
                {
                  "Headless": {
                    "Idempotency": {
                      "Caching": {
                        "KeyPrefix": "app:idem:",
                        "CacheName": "redis-shared"
                      }
                    }
                  }
                }
                """
            )
            .Should()
            .BeEmpty();

        schema
            .Validate("""{ "Headless": { "Idempotency": { "Caching": { "KeyPrefixTypo": "x" } } } }""")
            .Should()
            .NotBeEmpty();
    }

    [Fact]
    public void should_bind_cache_idempotency_options_via_parameterless_use_cache()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Headless:Idempotency:Caching:KeyPrefix"] = "custom:idem:",
                    ["Headless:Idempotency:Caching:CacheName"] = "remote-cache",
                }
            )
            .Build();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddHeadlessCaching(static setup => setup.UseInMemory());
        services.AddHeadlessIdempotency(static setup => setup.UseCache());

        using var provider = services.BuildServiceProvider();

        var options = provider.GetRequiredService<IOptions<CacheIdempotencyOptions>>().Value;
        options.KeyPrefix.Should().Be("custom:idem:");
        options.CacheName.Should().Be("remote-cache");
    }

    [Fact]
    public void should_report_configuration_key_when_parameterless_cache_idempotency_options_are_invalid()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Headless:Idempotency:Caching:KeyPrefix"] = "",
                }
            )
            .Build();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddHeadlessCaching(static setup => setup.UseInMemory());
        services.AddHeadlessIdempotency(static setup => setup.UseCache());

        using var provider = services.BuildServiceProvider();

        var act = () => provider.GetRequiredService<IOptions<CacheIdempotencyOptions>>().Value;
        act.Should()
            .Throw<OptionsValidationException>()
            .Which.Failures.Should()
            .Contain(static f => f.Contains("Headless:Idempotency:Caching:KeyPrefix", StringComparison.Ordinal));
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
