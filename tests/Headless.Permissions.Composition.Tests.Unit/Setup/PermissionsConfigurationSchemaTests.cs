// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text.Json;
using Headless.Permissions;
using Headless.Permissions.PostgreSql;
using Headless.Permissions.Sqlite;
using Headless.Permissions.SqlServer;
using Headless.Sql;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using NJsonSchema;

namespace Tests.Setup;

public sealed class PermissionsConfigurationSchemaTests
{
    [Fact]
    public async Task should_validate_permissions_core_schema_defaults_and_payloads()
    {
        PermissionManagementOptions.SectionPath.Should().Be("Headless:Permissions");
        PermissionsStorageOptions.SectionPath.Should().Be("Headless:Permissions:Storage");

        var schemaPath = RepositoryFiles.FullPath("src/Headless.Permissions/ConfigurationSchema.json");
        File.Exists(schemaPath).Should().BeTrue();

        var schemaJson = await File.ReadAllTextAsync(schemaPath, TestContext.Current.CancellationToken);
        using var doc = JsonDocument.Parse(schemaJson);

        var props = doc
            .RootElement.GetProperty("properties")
            .GetProperty("Headless")
            .GetProperty("properties")
            .GetProperty("Permissions")
            .GetProperty("properties");

        props.GetProperty("SaveStaticPermissionsToDatabase").GetProperty("default").GetBoolean().Should().BeTrue();
        props.GetProperty("IsDynamicPermissionStoreEnabled").GetProperty("default").GetBoolean().Should().BeFalse();
        props.GetProperty("GrantCacheExpiration").GetProperty("default").GetString().Should().Be("05:00:00");

        var storageProps = props.GetProperty("Storage").GetProperty("properties");
        storageProps.GetProperty("Schema").GetProperty("default").GetString().Should().Be("headless");
        storageProps.GetProperty("PermissionGrantsNameMaxLength").GetProperty("default").GetInt32().Should().Be(128);

        foreach (var property in props.EnumerateObject())
        {
            property.Value.GetProperty("description").GetString().Should().NotBeNullOrWhiteSpace();
        }

        foreach (var property in storageProps.EnumerateObject())
        {
            property.Value.GetProperty("description").GetString().Should().NotBeNullOrWhiteSpace();
        }

        var schema = await JsonSchema.FromJsonAsync(schemaJson, TestContext.Current.CancellationToken);

        schema
            .Validate(
                """
                {
                  "Headless": {
                    "Permissions": {
                      "IsDynamicPermissionStoreEnabled": true,
                      "PolicyNamePrefix": "permission:",
                      "GrantCacheExpiration": "01:00:00",
                      "Storage": {
                        "Schema": "authz",
                        "PermissionGrantsProviderKeyMaxLength": 128
                      }
                    }
                  }
                }
                """
            )
            .Should()
            .BeEmpty();

        schema.Validate("""{ "Headless": { "Permissions": { "UnknownKey": true } } }""").Should().NotBeEmpty();
        schema
            .Validate("""{ "Headless": { "Permissions": { "Storage": { "Schemaa": "x" } } } }""")
            .Should()
            .NotBeEmpty();
    }

    [Theory]
    [InlineData(
        "Headless.Permissions.Storage.PostgreSql",
        PostgreSqlPermissionsOptions.SectionPath,
        "Headless:Permissions:Storage:PostgreSql",
        "PostgreSql"
    )]
    [InlineData(
        "Headless.Permissions.Storage.Sqlite",
        SqlitePermissionsOptions.SectionPath,
        "Headless:Permissions:Storage:Sqlite",
        "Sqlite"
    )]
    [InlineData(
        "Headless.Permissions.Storage.SqlServer",
        SqlServerPermissionsOptions.SectionPath,
        "Headless:Permissions:Storage:SqlServer",
        "SqlServer"
    )]
    public async Task should_validate_permissions_relational_provider_schemas(
        string packageName,
        string actualSectionPath,
        string expectedSectionPath,
        string leafSegment
    )
    {
        actualSectionPath.Should().Be(expectedSectionPath);

        var schemaPath = RepositoryFiles.FullPath($"src/{packageName}/ConfigurationSchema.json");
        File.Exists(schemaPath).Should().BeTrue();

        var schemaJson = await File.ReadAllTextAsync(schemaPath, TestContext.Current.CancellationToken);
        using var doc = JsonDocument.Parse(schemaJson);

        var props = doc
            .RootElement.GetProperty("properties")
            .GetProperty("Headless")
            .GetProperty("properties")
            .GetProperty("Permissions")
            .GetProperty("properties")
            .GetProperty("Storage")
            .GetProperty("properties")
            .GetProperty(leafSegment)
            .GetProperty("properties");

        props.GetProperty("CommandTimeout").GetProperty("default").GetString().Should().Be("00:00:30");

        foreach (var property in props.EnumerateObject())
        {
            property.Value.GetProperty("description").GetString().Should().NotBeNullOrWhiteSpace();
        }

        var schema = await JsonSchema.FromJsonAsync(schemaJson, TestContext.Current.CancellationToken);

        schema
            .Validate(
                $$"""
                {
                  "Headless": {
                    "Permissions": {
                      "Storage": {
                        "{{leafSegment}}": {
                          "ConnectionString": "Host=localhost;Database=perms",
                          "CommandTimeout": "00:00:45"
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
            .Validate(
                $$"""
                {
                  "Headless": {
                    "Permissions": {
                      "Storage": {
                        "{{leafSegment}}": {
                          "ConnectionStringg": "x"
                        }
                      }
                    }
                  }
                }
                """
            )
            .Should()
            .NotBeEmpty();
    }

    [Fact]
    public void should_bind_permissions_management_storage_and_providers_from_canonical_sections()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Headless:Permissions:PolicyNamePrefix"] = "perm:",
                    ["Headless:Permissions:GrantCacheExpiration"] = "00:30:00",
                    ["Headless:Permissions:Storage:Schema"] = "authz",
                    ["Headless:Permissions:Storage:PermissionGrantsProviderKeyMaxLength"] = "128",
                    ["Headless:Permissions:Storage:PostgreSql:ConnectionString"] = "Host=localhost;Database=perms",
                    ["Headless:Permissions:Storage:PostgreSql:CommandTimeout"] = "00:01:20",
                }
            )
            .Build();

        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddHeadlessPermissions(setup =>
        {
            setup.ConfigureOptions();
            setup.ConfigureStorage();
            setup.UsePostgreSql();
        });

        using var provider = services.BuildServiceProvider();

        var mgmt = provider.GetRequiredService<IOptions<PermissionManagementOptions>>().Value;
        mgmt.PolicyNamePrefix.Should().Be("perm:");
        mgmt.GrantCacheExpiration.Should().Be(TimeSpan.FromMinutes(30));

        var storage = provider.GetRequiredService<IOptions<PermissionsStorageOptions>>().Value;
        storage.Schema.Should().Be("authz");
        storage.PermissionGrantsProviderKeyMaxLength.Should().Be(128);

        var pg = provider.GetRequiredService<IOptions<PostgreSqlPermissionsOptions>>().Value;
        pg.ConnectionString.Should().Be("Host=localhost;Database=perms");
        pg.CommandTimeout.Should().Be(TimeSpan.FromSeconds(80));
    }

    [Fact]
    public void should_bind_permissions_management_via_iconfiguration_and_sql_server_with_shared_connection_fallback()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Custom:Permissions:IsDynamicPermissionStoreEnabled"] = "true",
                    ["Headless:Permissions:Storage:SqlServer:CommandTimeout"] = "00:00:50",
                }
            )
            .Build();

        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddSqlServerSql("Server=localhost;Database=shared");
        services.AddHeadlessPermissions(setup =>
        {
            setup.ConfigureOptions(configuration.GetSection("Custom:Permissions"));
            setup.UseSqlServer();
        });

        using var provider = services.BuildServiceProvider();

        provider
            .GetRequiredService<IOptions<PermissionManagementOptions>>()
            .Value.IsDynamicPermissionStoreEnabled.Should()
            .BeTrue();

        var sql = provider.GetRequiredService<IOptions<SqlServerPermissionsOptions>>().Value;
        sql.ConnectionString.Should().Be("Server=localhost;Database=shared");
        sql.CommandTimeout.Should().Be(TimeSpan.FromSeconds(50));
    }

    [Fact]
    public void should_report_key_aware_validation_errors_and_preserve_bare_di_behavior()
    {
        var invalidConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Headless:Permissions:PolicyNamePrefix"] = "   ",
                    ["Headless:Permissions:Storage:SqlServer:CommandTimeout"] = "00:00:00",
                }
            )
            .Build();

        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(invalidConfig);
        services.AddHeadlessPermissions(setup =>
        {
            setup.ConfigureOptions();
            setup.UseSqlServer();
        });

        using var provider = services.BuildServiceProvider();

        var mgmtAct = () => provider.GetRequiredService<IOptions<PermissionManagementOptions>>().Value;
        var mgmtEx = mgmtAct
            .Should()
            .Throw<OptionsValidationException>()
            .WithMessage("*Headless:Permissions:PolicyNamePrefix*")
            .Which;
        mgmtEx.Failures.Should().ContainSingle();

        var sqlAct = () => provider.GetRequiredService<IOptions<SqlServerPermissionsOptions>>().Value;
        sqlAct
            .Should()
            .Throw<OptionsValidationException>()
            .WithMessage("*Headless:Permissions:Storage:SqlServer:ConnectionString*")
            .WithMessage("*Headless:Permissions:Storage:SqlServer:CommandTimeout*");

        var storageInvalidConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Headless:Permissions:Storage:PermissionGrantsNameMaxLength"] = "0",
                }
            )
            .Build();

        var storageServices = new ServiceCollection();
        storageServices.AddSingleton<IConfiguration>(storageInvalidConfig);
        storageServices.AddHeadlessPermissions(setup =>
        {
            setup.ConfigureStorage();
            setup.UseSqlServer("Server=localhost;Database=perms");
        });
        using var storageProvider = storageServices.BuildServiceProvider();
        var storageAct = () => storageProvider.GetRequiredService<IOptions<PermissionsStorageOptions>>().Value;
        storageAct
            .Should()
            .Throw<OptionsValidationException>()
            .WithMessage("*Headless:Permissions:Storage:PermissionGrantsNameMaxLength*");

        var bareServices = new ServiceCollection();
        bareServices.AddHeadlessPermissions(setup => setup.UseSqlServer());
        using var bareProvider = bareServices.BuildServiceProvider();
        var bareAct = () => bareProvider.GetRequiredService<IOptions<SqlServerPermissionsOptions>>().Value;
        bareAct.Should().Throw<InvalidOperationException>().WithMessage("*AddSqlServerSql(connectionString)*");
    }

    [Fact]
    public void should_compose_storage_overrides_and_support_sql_server_reload()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Headless:Permissions:Storage:Schema"] = "from_config",
                    ["Headless:Permissions:Storage:SqlServer:CommandTimeout"] = "00:00:45",
                }
            )
            .Build();

        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddSqlServerSql("Server=localhost;Database=shared");
        services.AddHeadlessPermissions(setup =>
        {
            setup.ConfigureStorage();
            setup.ConfigureStorage(options => options.PermissionGrantsTableName = "custom_grants");
            setup.UseSqlServer();
        });

        using var provider = services.BuildServiceProvider();

        var storage = provider.GetRequiredService<IOptions<PermissionsStorageOptions>>().Value;
        storage.Schema.Should().Be("from_config");
        storage.PermissionGrantsTableName.Should().Be("custom_grants");

        var monitor = provider.GetRequiredService<IOptionsMonitor<SqlServerPermissionsOptions>>();
        monitor.CurrentValue.CommandTimeout.Should().Be(TimeSpan.FromSeconds(45));

        configuration["Headless:Permissions:Storage:SqlServer:CommandTimeout"] = "00:02:00";
        configuration.Reload();

        monitor.CurrentValue.CommandTimeout.Should().Be(TimeSpan.FromMinutes(2));
    }

    [Fact]
    public void should_bind_reload_and_validate_sqlite_permissions_options_across_setup_overloads()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Headless:Permissions:Storage:Sqlite:CommandTimeout"] = "00:00:45",
                    ["Custom:Sqlite:ConnectionString"] = "Data Source=custom-permissions.db",
                    ["Custom:Sqlite:CommandTimeout"] = "00:01:05",
                }
            )
            .Build();

        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddSqliteSql("Data Source=shared-permissions.db");
        services.AddHeadlessPermissions(setup => setup.UseSqlite());

        using (var provider = services.BuildServiceProvider())
        {
            var monitor = provider.GetRequiredService<IOptionsMonitor<SqlitePermissionsOptions>>();
            monitor.CurrentValue.ConnectionString.Should().Be("Data Source=shared-permissions.db");
            monitor.CurrentValue.CommandTimeout.Should().Be(TimeSpan.FromSeconds(45));

            configuration["Headless:Permissions:Storage:Sqlite:CommandTimeout"] = "00:02:00";
            configuration.Reload();
            monitor.CurrentValue.CommandTimeout.Should().Be(TimeSpan.FromMinutes(2));
        }

        var configServices = new ServiceCollection();
        configServices.AddHeadlessPermissions(setup => setup.UseSqlite(configuration.GetSection("Custom:Sqlite")));
        using (var provider = configServices.BuildServiceProvider())
        {
            var opts = provider.GetRequiredService<IOptions<SqlitePermissionsOptions>>().Value;
            opts.ConnectionString.Should().Be("Data Source=custom-permissions.db");
            opts.CommandTimeout.Should().Be(TimeSpan.FromSeconds(65));
        }

        var factoryServices = new ServiceCollection();
        factoryServices.AddSingleton("Data Source=di-permissions.db");
        factoryServices.AddHeadlessPermissions(setup =>
            setup.UseSqlite(
                (options, sp) =>
                {
                    options.ConnectionString = sp.GetRequiredService<string>();
                    options.CommandTimeout = TimeSpan.FromSeconds(50);
                }
            )
        );
        using (var provider = factoryServices.BuildServiceProvider())
        {
            var opts = provider.GetRequiredService<IOptions<SqlitePermissionsOptions>>().Value;
            opts.ConnectionString.Should().Be("Data Source=di-permissions.db");
            opts.CommandTimeout.Should().Be(TimeSpan.FromSeconds(50));
        }

        var invalidConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Headless:Permissions:Storage:Sqlite:CommandTimeout"] = "00:00:00",
                }
            )
            .Build();
        var invalidServices = new ServiceCollection();
        invalidServices.AddSingleton<IConfiguration>(invalidConfig);
        invalidServices.AddHeadlessPermissions(setup => setup.UseSqlite());
        using (var provider = invalidServices.BuildServiceProvider())
        {
            var act = () => provider.GetRequiredService<IOptions<SqlitePermissionsOptions>>().Value;
            act.Should()
                .Throw<OptionsValidationException>()
                .WithMessage("*Headless:Permissions:Storage:Sqlite:ConnectionString*")
                .WithMessage("*Headless:Permissions:Storage:Sqlite:CommandTimeout*");
        }

        var bareServices = new ServiceCollection();
        bareServices.AddHeadlessPermissions(setup => setup.UseSqlite());
        using (var provider = bareServices.BuildServiceProvider())
        {
            var act = () => provider.GetRequiredService<IOptions<SqlitePermissionsOptions>>().Value;
            act.Should().Throw<InvalidOperationException>().WithMessage("*AddSqliteSql(connectionString)*");
        }
    }
}
