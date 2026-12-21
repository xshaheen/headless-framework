// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text.Json;
using Headless.Idempotency;
using Headless.Idempotency.PostgreSql;
using Headless.Idempotency.Sqlite;
using Headless.Idempotency.SqlServer;
using Headless.Sql;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using NJsonSchema;

namespace Tests;

public sealed class IdempotencyConfigurationSchemaTests
{
    private readonly string _repoRoot = _FindRepoRoot();

    [Fact]
    public async Task should_validate_idempotency_root_schema_and_payloads()
    {
        IdempotentOperationsOptions.SectionPath.Should().Be("Headless:Idempotency");
        IdempotencyStorageOptions.SectionPath.Should().Be("Headless:Idempotency:Storage");

        var schemaJson = await _ReadSchemaAsync("Headless.Idempotency");
        using var doc = JsonDocument.Parse(schemaJson);

        var props = doc
            .RootElement.GetProperty("properties")
            .GetProperty("Headless")
            .GetProperty("properties")
            .GetProperty("Idempotency")
            .GetProperty("properties");

        props.GetProperty("DefaultRetention").GetProperty("default").GetString().Should().Be("1.00:00:00");
        props.GetProperty("DefaultLeaseDuration").GetProperty("default").GetString().Should().Be("00:02:00");
        props.GetProperty("PurgeBatchSize").GetProperty("default").GetInt32().Should().Be(1000);

        var storageProps = props.GetProperty("Storage").GetProperty("properties");
        storageProps.GetProperty("Schema").GetProperty("default").GetString().Should().Be("headless");

        _AssertAllPropertiesDescribed(props);
        _AssertAllPropertiesDescribed(storageProps);

        var schema = await JsonSchema.FromJsonAsync(schemaJson, TestContext.Current.CancellationToken);

        schema
            .Validate(
                """
                {
                  "Headless": {
                    "Idempotency": {
                      "DefaultRetention": "12:00:00",
                      "DefaultLeaseDuration": "00:01:00",
                      "PurgeInterval": null,
                      "PurgeBatchSize": 500,
                      "Storage": { "Schema": "idem" }
                    }
                  }
                }
                """
            )
            .Should()
            .BeEmpty();

        schema.Validate("""{ "Headless": { "Idempotency": { "UnknownField": 1 } } }""").Should().NotBeEmpty();
    }

    [Theory]
    [InlineData("Headless.Idempotency.PostgreSql", "PostgreSql", PostgreSqlIdempotencyOptions.SectionPath)]
    [InlineData("Headless.Idempotency.SqlServer", "SqlServer", SqlServerIdempotencyOptions.SectionPath)]
    [InlineData("Headless.Idempotency.Sqlite", "Sqlite", SqliteIdempotencyOptions.SectionPath)]
    public async Task should_validate_relational_idempotency_provider_schemas(
        string packageName,
        string providerSegment,
        string expectedSectionPath
    )
    {
        expectedSectionPath.Should().Be($"Headless:Idempotency:{providerSegment}");

        var schemaJson = await _ReadSchemaAsync(packageName);
        using var doc = JsonDocument.Parse(schemaJson);

        var props = doc
            .RootElement.GetProperty("properties")
            .GetProperty("Headless")
            .GetProperty("properties")
            .GetProperty("Idempotency")
            .GetProperty("properties")
            .GetProperty(providerSegment)
            .GetProperty("properties");

        props.GetProperty("CommandTimeout").GetProperty("default").GetString().Should().Be("00:00:30");
        _AssertAllPropertiesDescribed(props);

        var schema = await JsonSchema.FromJsonAsync(schemaJson, TestContext.Current.CancellationToken);
        schema
            .Validate(
                $$"""
                {
                  "Headless": {
                    "Idempotency": {
                      "{{providerSegment}}": {
                        "ConnectionString": "Host=localhost;Database=idem",
                        "CommandTimeout": "00:00:45"
                      }
                    }
                  }
                }
                """
            )
            .Should()
            .BeEmpty();

        schema
            .Validate($$"""{ "Headless": { "Idempotency": { "{{providerSegment}}": { "BadProp": 1 } } } }""")
            .Should()
            .NotBeEmpty();
    }

    [Fact]
    public void should_bind_idempotency_options_storage_and_providers_via_parameterless_overloads()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Headless:Idempotency:PurgeBatchSize"] = "250",
                    ["Headless:Idempotency:Storage:Schema"] = "idem_schema",
                    ["Headless:Idempotency:PostgreSql:ConnectionString"] = "Host=localhost;Database=idem",
                    ["Headless:Idempotency:PostgreSql:CommandTimeout"] = "00:00:45",
                }
            )
            .Build();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddHeadlessIdempotency(static setup =>
        {
            setup.ConfigureOptions();
            setup.ConfigureStorage();
            setup.UsePostgreSql();
        });

        using var provider = services.BuildServiceProvider();

        provider.GetRequiredService<IOptions<IdempotentOperationsOptions>>().Value.PurgeBatchSize.Should().Be(250);
        provider.GetRequiredService<IOptions<IdempotencyStorageOptions>>().Value.Schema.Should().Be("idem_schema");

        var pg = provider.GetRequiredService<IOptions<PostgreSqlIdempotencyOptions>>().Value;
        pg.ConnectionString.Should().Be("Host=localhost;Database=idem");
        pg.CommandTimeout.Should().Be(TimeSpan.FromSeconds(45));
    }

    [Fact]
    public void should_report_configuration_key_when_parameterless_idempotency_options_are_invalid()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Headless:Idempotency:PurgeBatchSize"] = "0",
                    ["Headless:Idempotency:SqlServer:CommandTimeout"] = "00:00:00",
                }
            )
            .Build();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddSqlServerSql("Server=localhost;Database=shared");
        services.AddHeadlessIdempotency(static setup =>
        {
            setup.ConfigureOptions();
            setup.UseSqlServer();
        });

        using var provider = services.BuildServiceProvider();

        var rootAct = () => provider.GetRequiredService<IOptions<IdempotentOperationsOptions>>().Value;
        rootAct
            .Should()
            .Throw<OptionsValidationException>()
            .Which.Failures.Should()
            .Contain(static f => f.Contains("Headless:Idempotency:PurgeBatchSize", StringComparison.Ordinal));

        var sqlAct = () => provider.GetRequiredService<IOptions<SqlServerIdempotencyOptions>>().Value;
        sqlAct
            .Should()
            .Throw<OptionsValidationException>()
            .Which.Failures.Should()
            .Contain(static f => f.Contains("Headless:Idempotency:SqlServer:CommandTimeout", StringComparison.Ordinal));
    }

    [Fact]
    public void should_bind_sqlite_idempotency_and_combine_with_shared_connection()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Headless:Idempotency:Sqlite:CommandTimeout"] = "00:00:25",
                }
            )
            .Build();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddSqliteSql("Data Source=idem.db");
        services.AddHeadlessIdempotency(static setup => setup.UseSqlite());

        using var provider = services.BuildServiceProvider();

        var opts = provider.GetRequiredService<IOptions<SqliteIdempotencyOptions>>().Value;
        opts.ConnectionString.Should().Be("Data Source=idem.db");
        opts.CommandTimeout.Should().Be(TimeSpan.FromSeconds(25));
    }

    [Fact]
    public void should_preserve_call_order_precedence_between_delegate_and_configuration_overloads()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Headless:Idempotency:PurgeBatchSize"] = "400",
                    ["Headless:Idempotency:DefaultLeaseDuration"] = "00:03:00",
                }
            )
            .Build();

        // Action first, then parameterless ConfigureOptions() -> configuration overrides the earlier delegate.
        var configLast = new ServiceCollection();
        configLast.AddLogging();
        configLast.AddSingleton<IConfiguration>(configuration);
        configLast.AddHeadlessIdempotency(static setup =>
        {
            setup.ConfigureOptions(static o =>
            {
                o.PurgeBatchSize = 50;
                o.DefaultLeaseDuration = TimeSpan.FromSeconds(10);
            });
            setup.ConfigureOptions();
            setup.UsePostgreSql("Host=localhost;Database=idem");
        });

        using (var provider = configLast.BuildServiceProvider())
        {
            var opts = provider.GetRequiredService<IOptions<IdempotentOperationsOptions>>().Value;
            opts.PurgeBatchSize.Should().Be(400);
            opts.DefaultLeaseDuration.Should().Be(TimeSpan.FromMinutes(3));
        }

        // Explicit IConfiguration first, then Action -> delegate overrides configuration.
        var delegateLast = new ServiceCollection();
        delegateLast.AddLogging();
        delegateLast.AddHeadlessIdempotency(setup =>
        {
            setup.ConfigureOptions(configuration.GetSection(IdempotentOperationsOptions.SectionPath));
            setup.ConfigureOptions(static o => o.PurgeBatchSize = 750);
            setup.UsePostgreSql("Host=localhost;Database=idem");
        });

        using (var provider = delegateLast.BuildServiceProvider())
        {
            var opts = provider.GetRequiredService<IOptions<IdempotentOperationsOptions>>().Value;
            opts.PurgeBatchSize.Should().Be(750);
            opts.DefaultLeaseDuration.Should().Be(TimeSpan.FromMinutes(3));
        }
    }

    [Fact]
    public void should_report_configuration_key_for_invalid_storage_schema_and_partial_provider_section()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Headless:Idempotency:Storage:Schema"] = "bad schema!",
                    ["Headless:Idempotency:PostgreSql:CommandTimeout"] = "00:00:25",
                }
            )
            .Build();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddHeadlessIdempotency(static setup =>
        {
            setup.ConfigureStorage();
            setup.UsePostgreSql();
        });

        using var provider = services.BuildServiceProvider();

        var storageAct = () => provider.GetRequiredService<IOptions<IdempotencyStorageOptions>>().Value;
        storageAct
            .Should()
            .Throw<OptionsValidationException>()
            .Which.Failures.Should()
            .Contain(static f => f.Contains("Headless:Idempotency:Storage:Schema", StringComparison.Ordinal));

        var pgAct = () => provider.GetRequiredService<IOptions<PostgreSqlIdempotencyOptions>>().Value;
        pgAct
            .Should()
            .Throw<OptionsValidationException>()
            .Which.Failures.Should()
            .Contain(static f =>
                f.Contains("Headless:Idempotency:PostgreSql:ConnectionString", StringComparison.Ordinal)
            );
    }

    private async Task<string> _ReadSchemaAsync(string packageName)
    {
        var path = Path.Combine(_repoRoot, "src", packageName, "ConfigurationSchema.json");
        File.Exists(path).Should().BeTrue($"schema must exist at {path}");
        return await File.ReadAllTextAsync(path, TestContext.Current.CancellationToken);
    }

    private static void _AssertAllPropertiesDescribed(JsonElement props)
    {
        foreach (var property in props.EnumerateObject())
        {
            property.Value.GetProperty("description").GetString().Should().NotBeNullOrWhiteSpace(property.Name);
        }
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
