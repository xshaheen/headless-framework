// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text.Json;
using Headless.Couchbase;
using Headless.Couchbase.Managers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using NJsonSchema;

namespace Tests;

public sealed class CouchbaseConfigurationSchemaTests
{
    [Fact]
    public async Task should_validate_couchbase_schema_contents_defaults_and_payloads()
    {
        CouchbaseManagerOptions.SectionPath.Should().Be("Headless:Couchbase");

        var schemaPath = Path.Combine(_FindRepoRoot(), "src", "Headless.Couchbase", "ConfigurationSchema.json");
        File.Exists(schemaPath).Should().BeTrue();

        var schemaJson = await File.ReadAllTextAsync(schemaPath, TestContext.Current.CancellationToken);
        using var doc = JsonDocument.Parse(schemaJson);

        var props = doc
            .RootElement.GetProperty("properties")
            .GetProperty("Headless")
            .GetProperty("properties")
            .GetProperty("Couchbase")
            .GetProperty("properties");

        props.GetProperty("MaxRetries").GetProperty("default").GetInt32().Should().Be(3);
        props.GetProperty("RetryDelay").GetProperty("default").GetString().Should().Be("00:00:00.5000000");
        props.GetProperty("Timeout").GetProperty("default").GetString().Should().Be("00:00:10");
        foreach (var property in props.EnumerateObject())
        {
            property.Value.GetProperty("description").GetString().Should().NotBeNullOrWhiteSpace();
        }

        var schema = await JsonSchema.FromJsonAsync(schemaJson, TestContext.Current.CancellationToken);

        schema
            .Validate(
                """{ "Headless": { "Couchbase": { "MaxRetries": 5, "RetryDelay": "00:00:01", "Timeout": "00:00:20" } } }"""
            )
            .Should()
            .BeEmpty();

        schema.Validate("""{ "Headless": { "Couchbase": { "MaxRetriess": 5 } } }""").Should().NotBeEmpty();
    }

    [Fact]
    public void should_bind_section_via_parameterless_add_headless_couchbase_and_report_key_on_invalid_config()
    {
        var validConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Headless:Couchbase:MaxRetries"] = "6",
                    ["Headless:Couchbase:RetryDelay"] = "00:00:01",
                    ["Headless:Couchbase:Timeout"] = "00:00:15",
                }
            )
            .Build();

        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(validConfig);
        services.AddHeadlessCouchbase();

        using var provider = services.BuildServiceProvider();
        var options = provider.GetRequiredService<IOptions<CouchbaseManagerOptions>>().Value;
        options.MaxRetries.Should().Be(6);
        options.RetryDelay.Should().Be(TimeSpan.FromSeconds(1));
        options.Timeout.Should().Be(TimeSpan.FromSeconds(15));

        var invalidConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal) { ["Headless:Couchbase:MaxRetries"] = "0" }
            )
            .Build();

        var invalidServices = new ServiceCollection();
        invalidServices.AddSingleton<IConfiguration>(invalidConfig);
        invalidServices.AddHeadlessCouchbase();

        using var invalidProvider = invalidServices.BuildServiceProvider();
        var act = () => invalidProvider.GetRequiredService<IOptions<CouchbaseManagerOptions>>().Value;

        act.Should()
            .Throw<OptionsValidationException>()
            .Which.Failures.Should()
            .Contain(static failure => failure.Contains("Headless:Couchbase:MaxRetries", StringComparison.Ordinal));
    }

    [Fact]
    public void should_tolerate_missing_configuration_on_parameterless_add_headless_couchbase()
    {
        var services = new ServiceCollection();
        services.AddHeadlessCouchbase();

        using var provider = services.BuildServiceProvider();
        provider.GetRequiredService<IOptions<CouchbaseManagerOptions>>().Value.MaxRetries.Should().Be(3);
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
