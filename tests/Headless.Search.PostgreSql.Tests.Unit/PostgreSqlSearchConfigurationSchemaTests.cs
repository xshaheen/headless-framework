// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text.Json;
using Headless.Search;
using Headless.Search.PostgreSql;
using Headless.Sql;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using NJsonSchema;

namespace Tests;

public sealed class PostgreSqlSearchConfigurationSchemaTests
{
    private const string _ConnectionString = "Host=localhost;Database=search;Username=postgres;Password=unused";

    [Fact]
    public async Task should_validate_postgresql_search_schema_contents_defaults_and_payloads()
    {
        PostgreSqlSearchOptions.SectionPath.Should().Be("Headless:Search:PostgreSql");

        var schemaPath = Path.Combine(_FindRepoRoot(), "src", "Headless.Search.PostgreSql", "ConfigurationSchema.json");
        File.Exists(schemaPath).Should().BeTrue();

        var schemaJson = await File.ReadAllTextAsync(schemaPath, TestContext.Current.CancellationToken);
        using var doc = JsonDocument.Parse(schemaJson);

        var props = doc
            .RootElement.GetProperty("properties")
            .GetProperty("Headless")
            .GetProperty("properties")
            .GetProperty("Search")
            .GetProperty("properties")
            .GetProperty("PostgreSql")
            .GetProperty("properties");

        props.GetProperty("Schema").GetProperty("default").GetString().Should().Be("headless");
        foreach (var property in props.EnumerateObject())
        {
            property.Value.GetProperty("description").GetString().Should().NotBeNullOrWhiteSpace();
        }

        var schema = await JsonSchema.FromJsonAsync(schemaJson, TestContext.Current.CancellationToken);

        schema
            .Validate(
                """{ "Headless": { "Search": { "PostgreSql": { "ConnectionString": "Host=localhost", "Schema": "search" } } } }"""
            )
            .Should()
            .BeEmpty();

        schema
            .Validate("""{ "Headless": { "Search": { "PostgreSql": { "Schemaa": "search" } } } }""")
            .Should()
            .NotBeEmpty();
    }

    [Fact]
    public void should_bind_section_via_parameterless_use_postgresql_and_fallback_to_shared_connection()
    {
        var fullConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Headless:Search:PostgreSql:ConnectionString"] = _ConnectionString,
                    ["Headless:Search:PostgreSql:Schema"] = "search",
                }
            )
            .Build();

        var configServices = new ServiceCollection();
        configServices.AddLogging();
        configServices.AddSingleton<IConfiguration>(fullConfig);
        configServices.AddHeadlessSearch(static setup => setup.UsePostgreSql());

        using var configProvider = configServices.BuildServiceProvider();
        var configOptions = configProvider.GetRequiredService<IOptions<PostgreSqlSearchOptions>>().Value;
        configOptions.ConnectionString.Should().Be(_ConnectionString);
        configOptions.Schema.Should().Be("search");

        // Schema from configuration + ConnectionString from AddPostgreSqlSql shared connection
        var schemaOnlyConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Headless:Search:PostgreSql:Schema"] = "custom_search",
                }
            )
            .Build();

        var hybridServices = new ServiceCollection();
        hybridServices.AddLogging();
        hybridServices.AddSingleton<IConfiguration>(schemaOnlyConfig);
        hybridServices.AddPostgreSqlSql(_ConnectionString);
        hybridServices.AddHeadlessSearch(static setup => setup.UsePostgreSql());

        using var hybridProvider = hybridServices.BuildServiceProvider();
        var hybridOptions = hybridProvider.GetRequiredService<IOptions<PostgreSqlSearchOptions>>().Value;
        hybridOptions.ConnectionString.Should().Be(_ConnectionString);
        hybridOptions.Schema.Should().Be("custom_search");
    }

    [Fact]
    public void should_report_configuration_key_when_parameterless_postgresql_search_options_are_invalid()
    {
        var invalidConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Headless:Search:PostgreSql:Schema"] = "bad schema",
                }
            )
            .Build();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(invalidConfig);
        services.AddHeadlessSearch(static setup => setup.UsePostgreSql());

        using var provider = services.BuildServiceProvider();
        var act = () => provider.GetRequiredService<IOptions<PostgreSqlSearchOptions>>().Value;

        var failures = act.Should().Throw<OptionsValidationException>().Which.Failures;
        failures
            .Should()
            .Contain(static failure =>
                failure.Contains("Headless:Search:PostgreSql:ConnectionString", StringComparison.Ordinal)
            );
        failures
            .Should()
            .Contain(static failure => failure.Contains("Headless:Search:PostgreSql:Schema", StringComparison.Ordinal));
    }

    [Fact]
    public void should_throw_when_parameterless_use_postgresql_has_neither_section_nor_shared_connection()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHeadlessSearch(static setup => setup.UsePostgreSql());

        using var provider = services.BuildServiceProvider();
        var act = () => provider.GetRequiredService<IOptions<PostgreSqlSearchOptions>>().Value;

        act.Should().Throw<InvalidOperationException>();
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
