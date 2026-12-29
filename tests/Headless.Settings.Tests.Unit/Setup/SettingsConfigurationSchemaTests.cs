// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text.Json;
using Headless.Settings;
using Headless.Settings.PostgreSql;
using Headless.Settings.Sqlite;
using Headless.Settings.SqlServer;
using Headless.Sql;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using NJsonSchema;

namespace Tests.Setup;

public sealed class SettingsConfigurationSchemaTests
{
    [Fact]
    public async Task should_validate_settings_core_schema_defaults_and_payloads()
    {
        SettingManagementOptions.SectionPath.Should().Be("Headless:Settings");
        SettingsStorageOptions.SectionPath.Should().Be("Headless:Settings:Storage");

        var schemaPath = RepositoryFiles.FullPath("src/Headless.Settings/ConfigurationSchema.json");
        File.Exists(schemaPath).Should().BeTrue();

        var schemaJson = await File.ReadAllTextAsync(schemaPath, TestContext.Current.CancellationToken);
        using var doc = JsonDocument.Parse(schemaJson);

        var props = doc
            .RootElement.GetProperty("properties")
            .GetProperty("Headless")
            .GetProperty("properties")
            .GetProperty("Settings")
            .GetProperty("properties");

        props.GetProperty("SaveStaticSettingsToDatabase").GetProperty("default").GetBoolean().Should().BeTrue();
        props.GetProperty("IsDynamicSettingStoreEnabled").GetProperty("default").GetBoolean().Should().BeFalse();
        props.GetProperty("ValueCacheExpiration").GetProperty("default").GetString().Should().Be("05:00:00");

        var storageProps = props.GetProperty("Storage").GetProperty("properties");
        storageProps.GetProperty("Schema").GetProperty("default").GetString().Should().Be("headless");
        storageProps.GetProperty("SettingValuesValueMaxLength").GetProperty("default").GetInt32().Should().Be(2000);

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
                    "Settings": {
                      "IsDynamicSettingStoreEnabled": true,
                      "ValueCacheExpiration": "02:00:00",
                      "Storage": {
                        "Schema": "app_settings",
                        "SettingValuesProviderKeyMaxLength": 128
                      }
                    }
                  }
                }
                """
            )
            .Should()
            .BeEmpty();

        schema.Validate("""{ "Headless": { "Settings": { "UnknownKey": true } } }""").Should().NotBeEmpty();
        schema.Validate("""{ "Headless": { "Settings": { "Storage": { "Schemaa": "x" } } } }""").Should().NotBeEmpty();
    }

    [Theory]
    [InlineData(
        "Headless.Settings.Storage.PostgreSql",
        PostgreSqlSettingsOptions.SectionPath,
        "Headless:Settings:Storage:PostgreSql",
        "PostgreSql"
    )]
    [InlineData(
        "Headless.Settings.Storage.Sqlite",
        SqliteSettingsOptions.SectionPath,
        "Headless:Settings:Storage:Sqlite",
        "Sqlite"
    )]
    [InlineData(
        "Headless.Settings.Storage.SqlServer",
        SqlServerSettingsOptions.SectionPath,
        "Headless:Settings:Storage:SqlServer",
        "SqlServer"
    )]
    public async Task should_validate_settings_relational_provider_schemas(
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
            .GetProperty("Settings")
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
                    "Settings": {
                      "Storage": {
                        "{{leafSegment}}": {
                          "ConnectionString": "Host=localhost;Database=settings",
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
                    "Settings": {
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
    public void should_bind_settings_management_storage_and_providers_from_canonical_sections()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Headless:Settings:IsDynamicSettingStoreEnabled"] = "true",
                    ["Headless:Settings:ValueCacheExpiration"] = "01:00:00",
                    ["Headless:Settings:Storage:Schema"] = "app_settings",
                    ["Headless:Settings:Storage:SettingValuesProviderKeyMaxLength"] = "128",
                    ["Headless:Settings:Storage:PostgreSql:ConnectionString"] = "Host=localhost;Database=settings",
                    ["Headless:Settings:Storage:PostgreSql:CommandTimeout"] = "00:01:10",
                }
            )
            .Build();

        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddHeadlessSettings(setup =>
        {
            setup.ConfigureOptions();
            setup.ConfigureStorage();
            setup.UsePostgreSql();
        });

        using var provider = services.BuildServiceProvider();

        var mgmt = provider.GetRequiredService<IOptions<SettingManagementOptions>>().Value;
        mgmt.IsDynamicSettingStoreEnabled.Should().BeTrue();
        mgmt.ValueCacheExpiration.Should().Be(TimeSpan.FromHours(1));

        var storage = provider.GetRequiredService<IOptions<SettingsStorageOptions>>().Value;
        storage.Schema.Should().Be("app_settings");
        storage.SettingValuesProviderKeyMaxLength.Should().Be(128);

        var pg = provider.GetRequiredService<IOptions<PostgreSqlSettingsOptions>>().Value;
        pg.ConnectionString.Should().Be("Host=localhost;Database=settings");
        pg.CommandTimeout.Should().Be(TimeSpan.FromSeconds(70));
    }

    [Fact]
    public void should_bind_settings_management_via_iconfiguration_and_sql_server_with_shared_connection_fallback()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Custom:Settings:SaveStaticSettingsToDatabase"] = "false",
                    ["Headless:Settings:Storage:SqlServer:CommandTimeout"] = "00:00:50",
                }
            )
            .Build();

        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddSqlServerSql("Server=localhost;Database=shared");
        services.AddHeadlessSettings(setup =>
        {
            setup.ConfigureOptions(configuration.GetSection("Custom:Settings"));
            setup.UseSqlServer();
        });

        using var provider = services.BuildServiceProvider();

        provider
            .GetRequiredService<IOptions<SettingManagementOptions>>()
            .Value.SaveStaticSettingsToDatabase.Should()
            .BeFalse();

        var sql = provider.GetRequiredService<IOptions<SqlServerSettingsOptions>>().Value;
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
                    ["Headless:Settings:ValueCacheExpiration"] = "00:00:00",
                    ["Headless:Settings:Storage:PostgreSql:CommandTimeout"] = "00:00:00",
                }
            )
            .Build();

        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(invalidConfig);
        services.AddHeadlessSettings(setup =>
        {
            setup.ConfigureOptions();
            setup.UsePostgreSql();
        });

        using var provider = services.BuildServiceProvider();

        var mgmtAct = () => provider.GetRequiredService<IOptions<SettingManagementOptions>>().Value;
        var mgmtEx = mgmtAct
            .Should()
            .Throw<OptionsValidationException>()
            .WithMessage("*Headless:Settings:ValueCacheExpiration*")
            .Which;
        mgmtEx.Failures.Should().ContainSingle();

        var pgAct = () => provider.GetRequiredService<IOptions<PostgreSqlSettingsOptions>>().Value;
        pgAct
            .Should()
            .Throw<OptionsValidationException>()
            .WithMessage("*Headless:Settings:Storage:PostgreSql:ConnectionString*")
            .WithMessage("*Headless:Settings:Storage:PostgreSql:CommandTimeout*");

        var storageInvalidConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Headless:Settings:Storage:SettingValuesNameMaxLength"] = "0",
                }
            )
            .Build();

        var storageServices = new ServiceCollection();
        storageServices.AddSingleton<IConfiguration>(storageInvalidConfig);
        storageServices.AddHeadlessSettings(setup =>
        {
            setup.ConfigureStorage();
            setup.UsePostgreSql("Host=localhost;Database=settings");
        });
        using var storageProvider = storageServices.BuildServiceProvider();
        var storageAct = () => storageProvider.GetRequiredService<IOptions<SettingsStorageOptions>>().Value;
        storageAct
            .Should()
            .Throw<OptionsValidationException>()
            .WithMessage("*Headless:Settings:Storage:SettingValuesNameMaxLength*");

        var bareServices = new ServiceCollection();
        bareServices.AddHeadlessSettings(setup => setup.UsePostgreSql());
        using var bareProvider = bareServices.BuildServiceProvider();
        var bareAct = () => bareProvider.GetRequiredService<IOptions<PostgreSqlSettingsOptions>>().Value;
        bareAct.Should().Throw<InvalidOperationException>().WithMessage("*AddPostgreSqlSql(connectionString)*");
    }

    [Fact]
    public void should_compose_storage_overrides_and_support_postgresql_reload()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Headless:Settings:Storage:Schema"] = "from_config",
                    ["Headless:Settings:Storage:PostgreSql:CommandTimeout"] = "00:00:45",
                }
            )
            .Build();

        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddPostgreSqlSql("Host=localhost;Database=shared");
        services.AddHeadlessSettings(setup =>
        {
            setup.ConfigureStorage();
            setup.ConfigureStorage(options => options.SettingValuesTableName = "custom_settings");
            setup.UsePostgreSql();
        });

        using var provider = services.BuildServiceProvider();

        var storage = provider.GetRequiredService<IOptions<SettingsStorageOptions>>().Value;
        storage.Schema.Should().Be("from_config");
        storage.SettingValuesTableName.Should().Be("custom_settings");

        var monitor = provider.GetRequiredService<IOptionsMonitor<PostgreSqlSettingsOptions>>();
        monitor.CurrentValue.CommandTimeout.Should().Be(TimeSpan.FromSeconds(45));

        configuration["Headless:Settings:Storage:PostgreSql:CommandTimeout"] = "00:02:00";
        configuration.Reload();

        monitor.CurrentValue.CommandTimeout.Should().Be(TimeSpan.FromMinutes(2));
    }

    [Fact]
    public void should_bind_reload_and_validate_sqlite_settings_options_across_setup_overloads()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Headless:Settings:Storage:Sqlite:CommandTimeout"] = "00:00:45",
                    ["Custom:Sqlite:ConnectionString"] = "Data Source=custom-settings.db",
                    ["Custom:Sqlite:CommandTimeout"] = "00:01:05",
                }
            )
            .Build();

        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddSqliteSql("Data Source=shared-settings.db");
        services.AddHeadlessSettings(setup => setup.UseSqlite());

        using (var provider = services.BuildServiceProvider())
        {
            var monitor = provider.GetRequiredService<IOptionsMonitor<SqliteSettingsOptions>>();
            monitor.CurrentValue.ConnectionString.Should().Be("Data Source=shared-settings.db");
            monitor.CurrentValue.CommandTimeout.Should().Be(TimeSpan.FromSeconds(45));

            configuration["Headless:Settings:Storage:Sqlite:CommandTimeout"] = "00:02:00";
            configuration.Reload();
            monitor.CurrentValue.CommandTimeout.Should().Be(TimeSpan.FromMinutes(2));
        }

        var configServices = new ServiceCollection();
        configServices.AddHeadlessSettings(setup => setup.UseSqlite(configuration.GetSection("Custom:Sqlite")));
        using (var provider = configServices.BuildServiceProvider())
        {
            var opts = provider.GetRequiredService<IOptions<SqliteSettingsOptions>>().Value;
            opts.ConnectionString.Should().Be("Data Source=custom-settings.db");
            opts.CommandTimeout.Should().Be(TimeSpan.FromSeconds(65));
        }

        var factoryServices = new ServiceCollection();
        factoryServices.AddSingleton("Data Source=di-settings.db");
        factoryServices.AddHeadlessSettings(setup =>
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
            var opts = provider.GetRequiredService<IOptions<SqliteSettingsOptions>>().Value;
            opts.ConnectionString.Should().Be("Data Source=di-settings.db");
            opts.CommandTimeout.Should().Be(TimeSpan.FromSeconds(50));
        }

        var invalidConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Headless:Settings:Storage:Sqlite:CommandTimeout"] = "00:00:00",
                }
            )
            .Build();
        var invalidServices = new ServiceCollection();
        invalidServices.AddSingleton<IConfiguration>(invalidConfig);
        invalidServices.AddHeadlessSettings(setup => setup.UseSqlite());
        using (var provider = invalidServices.BuildServiceProvider())
        {
            var act = () => provider.GetRequiredService<IOptions<SqliteSettingsOptions>>().Value;
            act.Should()
                .Throw<OptionsValidationException>()
                .WithMessage("*Headless:Settings:Storage:Sqlite:ConnectionString*")
                .WithMessage("*Headless:Settings:Storage:Sqlite:CommandTimeout*");
        }

        var bareServices = new ServiceCollection();
        bareServices.AddHeadlessSettings(setup => setup.UseSqlite());
        using (var provider = bareServices.BuildServiceProvider())
        {
            var act = () => provider.GetRequiredService<IOptions<SqliteSettingsOptions>>().Value;
            act.Should().Throw<InvalidOperationException>().WithMessage("*AddSqliteSql(connectionString)*");
        }
    }
}
