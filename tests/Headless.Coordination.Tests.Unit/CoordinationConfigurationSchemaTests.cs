// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text.Json;
using Headless.Coordination;
using Headless.Coordination.PostgreSql;
using Headless.Coordination.Redis;
using Headless.Coordination.Sqlite;
using Headless.Coordination.SqlServer;
using Headless.Sql;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using NJsonSchema;

namespace Tests;

public sealed class CoordinationConfigurationSchemaTests
{
    private readonly string _repoRoot = _FindRepoRoot();

    [Fact]
    public async Task should_validate_coordination_root_schema_and_payloads()
    {
        CoordinationOptions.SectionPath.Should().Be("Headless:Coordination");
        CoordinationStorageOptions.SectionPath.Should().Be("Headless:Coordination:Storage");

        var schemaJson = await _ReadSchemaAsync("Headless.Coordination");
        using var doc = JsonDocument.Parse(schemaJson);

        var section = doc
            .RootElement.GetProperty("properties")
            .GetProperty("Headless")
            .GetProperty("properties")
            .GetProperty("Coordination");

        var props = section.GetProperty("properties");
        props.GetProperty("ClusterName").GetProperty("default").GetString().Should().Be("default");
        props.GetProperty("HeartbeatInterval").GetProperty("default").GetString().Should().Be("00:00:05");
        props.GetProperty("SuspicionThreshold").GetProperty("default").GetString().Should().Be("00:00:15");
        props.GetProperty("DeadThreshold").GetProperty("default").GetString().Should().Be("00:00:30");
        props.GetProperty("MembershipLostBehavior").GetProperty("default").GetString().Should().Be("StopApplication");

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
                    "Coordination": {
                      "ClusterName": "prod",
                      "HeartbeatInterval": "00:00:05",
                      "SuspicionThreshold": "00:00:15",
                      "DeadThreshold": "00:00:30",
                      "MembershipLostBehavior": "StopMembershipOnly",
                      "Storage": { "Schema": "coord" }
                    }
                  }
                }
                """
            )
            .Should()
            .BeEmpty();

        schema.Validate("""{ "Headless": { "Coordination": { "ClusterNameTypo": "prod" } } }""").Should().NotBeEmpty();

        schema
            .Validate("""{ "Headless": { "Coordination": { "MembershipLostBehavior": "InvalidBehavior" } } }""")
            .Should()
            .NotBeEmpty();

        schema
            .Validate("""{ "Headless": { "Coordination": { "Storage": { "SchemaTypo": "x" } } } }""")
            .Should()
            .NotBeEmpty();
    }

    [Theory]
    [InlineData("Headless.Coordination.PostgreSql", "PostgreSql", PostgreSqlCoordinationOptions.SectionPath)]
    [InlineData("Headless.Coordination.SqlServer", "SqlServer", SqlServerCoordinationOptions.SectionPath)]
    [InlineData("Headless.Coordination.Sqlite", "Sqlite", SqliteCoordinationOptions.SectionPath)]
    public async Task should_validate_relational_coordination_provider_schemas(
        string packageName,
        string providerSegment,
        string expectedSectionPath
    )
    {
        expectedSectionPath.Should().Be($"Headless:Coordination:{providerSegment}");

        var schemaJson = await _ReadSchemaAsync(packageName);
        using var doc = JsonDocument.Parse(schemaJson);

        var props = doc
            .RootElement.GetProperty("properties")
            .GetProperty("Headless")
            .GetProperty("properties")
            .GetProperty("Coordination")
            .GetProperty("properties")
            .GetProperty(providerSegment)
            .GetProperty("properties");

        props.TryGetProperty("DataSource", out _).Should().BeFalse();
        props.GetProperty("CommandTimeout").GetProperty("default").GetString().Should().Be("00:00:30");
        _AssertAllPropertiesDescribed(props);

        var schema = await JsonSchema.FromJsonAsync(schemaJson, TestContext.Current.CancellationToken);

        schema
            .Validate(
                $$"""
                {
                  "Headless": {
                    "Coordination": {
                      "{{providerSegment}}": {
                        "ConnectionString": "Host=localhost",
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
            .Validate($$"""{ "Headless": { "Coordination": { "{{providerSegment}}": { "UnknownKey": 1 } } } }""")
            .Should()
            .NotBeEmpty();
    }

    [Fact]
    public async Task should_validate_redis_coordination_schema_and_payloads()
    {
        RedisCoordinationOptions.SectionPath.Should().Be("Headless:Coordination:Redis");

        var schemaJson = await _ReadSchemaAsync("Headless.Coordination.Redis");
        using var doc = JsonDocument.Parse(schemaJson);

        var props = doc
            .RootElement.GetProperty("properties")
            .GetProperty("Headless")
            .GetProperty("properties")
            .GetProperty("Coordination")
            .GetProperty("properties")
            .GetProperty("Redis")
            .GetProperty("properties");

        props.GetProperty("RedisCleanupInterval").GetProperty("default").GetString().Should().Be("00:05:00");
        props.GetProperty("RedisKnownNodeRetention").GetProperty("default").GetString().Should().Be("7.00:00:00");
        _AssertAllPropertiesDescribed(props);

        var schema = await JsonSchema.FromJsonAsync(schemaJson, TestContext.Current.CancellationToken);

        schema
            .Validate(
                """
                {
                  "Headless": {
                    "Coordination": {
                      "Redis": {
                        "RedisCleanupInterval": "00:02:00",
                        "RedisKnownNodeRetention": "1.00:00:00"
                      }
                    }
                  }
                }
                """
            )
            .Should()
            .BeEmpty();

        schema
            .Validate("""{ "Headless": { "Coordination": { "Redis": { "CleanupTypo": "00:02:00" } } } }""")
            .Should()
            .NotBeEmpty();
    }

    [Fact]
    public void should_bind_coordination_and_storage_options_via_parameterless_overloads()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Headless:Coordination:ClusterName"] = "alpha",
                    ["Headless:Coordination:HeartbeatInterval"] = "00:00:02",
                    ["Headless:Coordination:SuspicionThreshold"] = "00:00:06",
                    ["Headless:Coordination:DeadThreshold"] = "00:00:12",
                    ["Headless:Coordination:Storage:Schema"] = "coord_schema",
                    ["Headless:Coordination:PostgreSql:ConnectionString"] = "Host=localhost;Database=coord",
                    ["Headless:Coordination:PostgreSql:CommandTimeout"] = "00:00:45",
                }
            )
            .Build();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddHeadlessCoordination(static setup =>
        {
            setup.Configure();
            setup.ConfigureStorage();
            setup.UsePostgreSql();
        });

        using var provider = services.BuildServiceProvider();

        var options = provider.GetRequiredService<IOptions<CoordinationOptions>>().Value;
        options.ClusterName.Should().Be("alpha");
        options.HeartbeatInterval.Should().Be(TimeSpan.FromSeconds(2));

        var storage = provider.GetRequiredService<IOptions<CoordinationStorageOptions>>().Value;
        storage.Schema.Should().Be("coord_schema");

        var pg = provider.GetRequiredService<IOptions<PostgreSqlCoordinationOptions>>().Value;
        pg.ConnectionString.Should().Be("Host=localhost;Database=coord");
        pg.CommandTimeout.Should().Be(TimeSpan.FromSeconds(45));
    }

    [Fact]
    public void should_report_configuration_key_when_parameterless_coordination_options_are_invalid()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Headless:Coordination:ClusterName"] = "invalid cluster name!",
                    ["Headless:Coordination:Redis:RedisCleanupInterval"] = "00:00:00",
                }
            )
            .Build();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddHeadlessCoordination(static setup =>
        {
            setup.Configure();
            setup.UseRedis();
        });

        using var provider = services.BuildServiceProvider();

        var coordAct = () => provider.GetRequiredService<IOptions<CoordinationOptions>>().Value;
        coordAct
            .Should()
            .Throw<OptionsValidationException>()
            .Which.Failures.Should()
            .Contain(static f => f.Contains("Headless:Coordination:ClusterName", StringComparison.Ordinal));

        var redisAct = () => provider.GetRequiredService<IOptions<RedisCoordinationOptions>>().Value;
        redisAct
            .Should()
            .Throw<OptionsValidationException>()
            .Which.Failures.Should()
            .Contain(static f =>
                f.Contains("Headless:Coordination:Redis:RedisCleanupInterval", StringComparison.Ordinal)
            );
    }

    [Fact]
    public void should_bind_sqlserver_and_sqlite_coordination_and_combine_with_shared_connection()
    {
        // SQL Server: combines AddSqlServerSql with appsettings CommandTimeout override
        var sqlConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Headless:Coordination:SqlServer:CommandTimeout"] = "00:01:00",
                }
            )
            .Build();

        var sqlServices = new ServiceCollection();
        sqlServices.AddLogging();
        sqlServices.AddSingleton<IConfiguration>(sqlConfig);
        sqlServices.AddSqlServerSql("Server=localhost;Database=shared");
        sqlServices.AddHeadlessCoordination(static setup => setup.UseSqlServer());

        using (var provider = sqlServices.BuildServiceProvider())
        {
            var opts = provider.GetRequiredService<IOptions<SqlServerCoordinationOptions>>().Value;
            opts.ConnectionString.Should().Be("Server=localhost;Database=shared");
            opts.CommandTimeout.Should().Be(TimeSpan.FromMinutes(1));
        }

        // SQLite: binds directly from canonical section and reports key-aware validation failure
        var sqliteInvalidConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Headless:Coordination:Sqlite:CommandTimeout"] = "00:00:00",
                }
            )
            .Build();

        var sqliteServices = new ServiceCollection();
        sqliteServices.AddLogging();
        sqliteServices.AddSingleton<IConfiguration>(sqliteInvalidConfig);
        sqliteServices.AddHeadlessCoordination(static setup => setup.UseSqlite());

        using (var provider = sqliteServices.BuildServiceProvider())
        {
            var act = () => provider.GetRequiredService<IOptions<SqliteCoordinationOptions>>().Value;
            act.Should()
                .Throw<OptionsValidationException>()
                .Which.Failures.Should()
                .Contain(static f =>
                    f.Contains("Headless:Coordination:Sqlite:CommandTimeout", StringComparison.Ordinal)
                );
        }
    }

    [Fact]
    public void should_preserve_missing_shared_connection_error_when_no_config_section_exists()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHeadlessCoordination(static setup => setup.UsePostgreSql());

        using var provider = services.BuildServiceProvider();
        var act = () => provider.GetRequiredService<IOptions<PostgreSqlCoordinationOptions>>().Value;

        act.Should().Throw<InvalidOperationException>().WithMessage("*AddPostgreSqlSql(connectionString)*");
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
