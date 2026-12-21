// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text.Json;
using Headless.DistributedLocks;
using Headless.DistributedLocks.PostgreSql;
using Headless.DistributedLocks.SqlServer;
using Headless.Sql;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using NJsonSchema;

namespace Tests;

public sealed class DistributedLocksConfigurationSchemaTests
{
    private readonly string _repoRoot = _FindRepoRoot();

    [Fact]
    public async Task should_validate_distributed_locks_root_schema_and_payloads()
    {
        DistributedLockOptions.SectionPath.Should().Be("Headless:DistributedLocks");
        DistributedLocksStorageOptions.SectionPath.Should().Be("Headless:DistributedLocks:Storage");

        var schemaJson = await _ReadSchemaAsync("Headless.DistributedLocks");
        using var doc = JsonDocument.Parse(schemaJson);

        var props = doc
            .RootElement.GetProperty("properties")
            .GetProperty("Headless")
            .GetProperty("properties")
            .GetProperty("DistributedLocks")
            .GetProperty("properties");

        props.GetProperty("KeyPrefix").GetProperty("default").GetString().Should().Be("distributed-lock:");
        props.GetProperty("MaxResourceNameLength").GetProperty("default").GetInt32().Should().Be(1024);
        props.GetProperty("DisposeTimeout").GetProperty("default").GetString().Should().Be("00:00:10");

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
                    "DistributedLocks": {
                      "KeyPrefix": "locks:",
                      "MaxResourceNameLength": 512,
                      "PollingCadenceFraction": 0.25,
                      "DisposeTimeout": "00:00:15",
                      "Storage": { "Schema": "locks" }
                    }
                  }
                }
                """
            )
            .Should()
            .BeEmpty();

        schema.Validate("""{ "Headless": { "DistributedLocks": { "UnknownOption": true } } }""").Should().NotBeEmpty();
    }

    [Fact]
    public async Task should_validate_postgresql_and_sqlserver_distributed_locks_schemas()
    {
        PostgreSqlDistributedLockOptions.SectionPath.Should().Be("Headless:DistributedLocks:PostgreSql");
        SqlServerDistributedLockOptions.SectionPath.Should().Be("Headless:DistributedLocks:SqlServer");

        var pgJson = await _ReadSchemaAsync("Headless.DistributedLocks.PostgreSql");
        using (var doc = JsonDocument.Parse(pgJson))
        {
            var props = doc
                .RootElement.GetProperty("properties")
                .GetProperty("Headless")
                .GetProperty("properties")
                .GetProperty("DistributedLocks")
                .GetProperty("properties")
                .GetProperty("PostgreSql")
                .GetProperty("properties");

            props.TryGetProperty("DataSource", out _).Should().BeFalse();
            props.GetProperty("EnablePushWakeup").GetProperty("default").GetBoolean().Should().BeTrue();
            props.GetProperty("CommandTimeout").GetProperty("default").GetString().Should().Be("00:00:30");
            _AssertAllPropertiesDescribed(props);
        }

        var pgSchema = await JsonSchema.FromJsonAsync(pgJson, TestContext.Current.CancellationToken);
        pgSchema
            .Validate(
                """
                {
                  "Headless": {
                    "DistributedLocks": {
                      "PostgreSql": {
                        "ConnectionString": "Host=localhost;Database=locks",
                        "EnablePushWakeup": false,
                        "CommandTimeout": "00:00:45"
                      }
                    }
                  }
                }
                """
            )
            .Should()
            .BeEmpty();
        pgSchema
            .Validate("""{ "Headless": { "DistributedLocks": { "PostgreSql": { "BadProp": 1 } } } }""")
            .Should()
            .NotBeEmpty();

        var sqlJson = await _ReadSchemaAsync("Headless.DistributedLocks.SqlServer");
        using (var doc = JsonDocument.Parse(sqlJson))
        {
            var props = doc
                .RootElement.GetProperty("properties")
                .GetProperty("Headless")
                .GetProperty("properties")
                .GetProperty("DistributedLocks")
                .GetProperty("properties")
                .GetProperty("SqlServer")
                .GetProperty("properties");

            props.GetProperty("EnableFencing").GetProperty("default").GetBoolean().Should().BeTrue();
            props.GetProperty("ConnectionProbeInterval").GetProperty("default").GetString().Should().Be("00:00:30");
            _AssertAllPropertiesDescribed(props);
        }

        var sqlSchema = await JsonSchema.FromJsonAsync(sqlJson, TestContext.Current.CancellationToken);
        sqlSchema
            .Validate(
                """
                {
                  "Headless": {
                    "DistributedLocks": {
                      "SqlServer": {
                        "ConnectionString": "Server=localhost;Database=locks",
                        "EnableFencing": true
                      }
                    }
                  }
                }
                """
            )
            .Should()
            .BeEmpty();
        sqlSchema
            .Validate("""{ "Headless": { "DistributedLocks": { "SqlServer": { "BadProp": 1 } } } }""")
            .Should()
            .NotBeEmpty();
    }

    [Fact]
    public void should_bind_distributed_locks_and_provider_options_via_parameterless_overloads()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Headless:DistributedLocks:KeyPrefix"] = "custom-lock:",
                    ["Headless:DistributedLocks:MaxResourceNameLength"] = "256",
                    ["Headless:DistributedLocks:Storage:Schema"] = "lock_schema",
                    ["Headless:DistributedLocks:PostgreSql:ConnectionString"] = "Host=localhost;Database=locks",
                    ["Headless:DistributedLocks:PostgreSql:EnablePushWakeup"] = "false",
                }
            )
            .Build();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddHeadlessDistributedLocks(static setup =>
        {
            setup.ConfigureOptions();
            setup.ConfigureStorage();
            setup.UsePostgreSql();
        });

        using var provider = services.BuildServiceProvider();

        var lockOptions = provider.GetRequiredService<IOptions<DistributedLockOptions>>().Value;
        lockOptions.KeyPrefix.Should().Be("custom-lock:");
        lockOptions.MaxResourceNameLength.Should().Be(256);

        var storage = provider.GetRequiredService<IOptions<DistributedLocksStorageOptions>>().Value;
        storage.Schema.Should().Be("lock_schema");

        var pg = provider.GetRequiredService<IOptions<PostgreSqlDistributedLockOptions>>().Value;
        pg.ConnectionString.Should().Be("Host=localhost;Database=locks");
        pg.EnablePushWakeup.Should().BeFalse();
    }

    [Fact]
    public void should_report_configuration_key_when_parameterless_distributed_locks_options_are_invalid()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Headless:DistributedLocks:MaxResourceNameLength"] = "0",
                    ["Headless:DistributedLocks:SqlServer:CommandTimeout"] = "00:00:00",
                }
            )
            .Build();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddSqlServerSql("Server=localhost;Database=shared");
        services.AddHeadlessDistributedLocks(static setup =>
        {
            setup.ConfigureOptions();
            setup.UseSqlServer();
        });

        using var provider = services.BuildServiceProvider();

        var rootAct = () => provider.GetRequiredService<IOptions<DistributedLockOptions>>().Value;
        rootAct
            .Should()
            .Throw<OptionsValidationException>()
            .Which.Failures.Should()
            .Contain(static f =>
                f.Contains("Headless:DistributedLocks:MaxResourceNameLength", StringComparison.Ordinal)
            );

        var sqlAct = () => provider.GetRequiredService<IOptions<SqlServerDistributedLockOptions>>().Value;
        sqlAct
            .Should()
            .Throw<OptionsValidationException>()
            .Which.Failures.Should()
            .Contain(static f =>
                f.Contains("Headless:DistributedLocks:SqlServer:CommandTimeout", StringComparison.Ordinal)
            );
    }

    [Fact]
    public void should_fall_back_to_shared_postgresql_connection_and_throw_when_neither_section_nor_shared_exists()
    {
        var partialConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Headless:DistributedLocks:PostgreSql:EnablePushWakeup"] = "false",
                }
            )
            .Build();

        var withShared = new ServiceCollection();
        withShared.AddLogging();
        withShared.AddSingleton<IConfiguration>(partialConfig);
        withShared.AddPostgreSqlSql("Host=localhost;Database=shared_locks");
        withShared.AddHeadlessDistributedLocks(static setup => setup.UsePostgreSql());

        using (var provider = withShared.BuildServiceProvider())
        {
            var pg = provider.GetRequiredService<IOptions<PostgreSqlDistributedLockOptions>>().Value;
            pg.ConnectionString.Should().Be("Host=localhost;Database=shared_locks");
            pg.EnablePushWakeup.Should().BeFalse();
        }

        var missingAll = new ServiceCollection();
        missingAll.AddLogging();
        missingAll.AddHeadlessDistributedLocks(static setup => setup.UsePostgreSql());

        using (var provider = missingAll.BuildServiceProvider())
        {
            var act = () => provider.GetRequiredService<IOptions<PostgreSqlDistributedLockOptions>>().Value;
            act.Should().Throw<InvalidOperationException>().WithMessage("*AddPostgreSqlSql*");
        }
    }

    [Fact]
    public void should_report_configuration_key_when_storage_schema_is_invalid()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Headless:DistributedLocks:Storage:Schema"] = "bad schema!",
                    ["Headless:DistributedLocks:PostgreSql:ConnectionString"] = "Host=localhost;Database=locks",
                }
            )
            .Build();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddHeadlessDistributedLocks(static setup =>
        {
            setup.ConfigureStorage();
            setup.UsePostgreSql();
        });

        using var provider = services.BuildServiceProvider();

        var act = () => provider.GetRequiredService<IOptions<DistributedLocksStorageOptions>>().Value;
        act.Should()
            .Throw<OptionsValidationException>()
            .Which.Failures.Should()
            .Contain(static f => f.Contains("Headless:DistributedLocks:Storage:Schema", StringComparison.Ordinal));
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
