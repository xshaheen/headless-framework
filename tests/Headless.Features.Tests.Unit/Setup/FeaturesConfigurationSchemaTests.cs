// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text.Json;
using Headless.Features;
using Headless.Features.PostgreSql;
using Headless.Features.Sqlite;
using Headless.Features.SqlServer;
using Headless.Sql;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using NJsonSchema;

namespace Tests.Setup;

public sealed class FeaturesConfigurationSchemaTests
{
    [Fact]
    public async Task should_validate_features_core_schema_defaults_and_payloads()
    {
        FeatureManagementOptions.SectionPath.Should().Be("Headless:Features");
        FeaturesStorageOptions.SectionPath.Should().Be("Headless:Features:Storage");

        var schemaPath = RepositoryFiles.FullPath("src/Headless.Features/ConfigurationSchema.json");
        File.Exists(schemaPath).Should().BeTrue();

        var schemaJson = await File.ReadAllTextAsync(schemaPath, TestContext.Current.CancellationToken);
        using var doc = JsonDocument.Parse(schemaJson);

        var props = doc
            .RootElement.GetProperty("properties")
            .GetProperty("Headless")
            .GetProperty("properties")
            .GetProperty("Features")
            .GetProperty("properties");

        props.GetProperty("SaveStaticFeaturesToDatabase").GetProperty("default").GetBoolean().Should().BeTrue();
        props.GetProperty("IsDynamicFeatureStoreEnabled").GetProperty("default").GetBoolean().Should().BeFalse();
        props
            .GetProperty("DynamicDefinitionsMemoryCacheExpiration")
            .GetProperty("default")
            .GetString()
            .Should()
            .Be("00:00:30");

        var storageProps = props.GetProperty("Storage").GetProperty("properties");
        storageProps.GetProperty("Schema").GetProperty("default").GetString().Should().Be("headless");
        storageProps.GetProperty("FeatureValuesNameMaxLength").GetProperty("default").GetInt32().Should().Be(128);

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
                    "Features": {
                      "SaveStaticFeaturesToDatabase": false,
                      "IsDynamicFeatureStoreEnabled": true,
                      "DynamicDefinitionsMemoryCacheExpiration": "00:01:00",
                      "Storage": {
                        "Schema": "app_features",
                        "FeatureValuesProviderKeyMaxLength": 128
                      }
                    }
                  }
                }
                """
            )
            .Should()
            .BeEmpty();

        schema.Validate("""{ "Headless": { "Features": { "UnknownKey": true } } }""").Should().NotBeEmpty();
        schema.Validate("""{ "Headless": { "Features": { "Storage": { "Schemaa": "x" } } } }""").Should().NotBeEmpty();
    }

    [Theory]
    [InlineData(
        "Headless.Features.Storage.PostgreSql",
        PostgreSqlFeaturesOptions.SectionPath,
        "Headless:Features:Storage:PostgreSql",
        "PostgreSql"
    )]
    [InlineData(
        "Headless.Features.Storage.Sqlite",
        SqliteFeaturesOptions.SectionPath,
        "Headless:Features:Storage:Sqlite",
        "Sqlite"
    )]
    [InlineData(
        "Headless.Features.Storage.SqlServer",
        SqlServerFeaturesOptions.SectionPath,
        "Headless:Features:Storage:SqlServer",
        "SqlServer"
    )]
    public async Task should_validate_features_relational_provider_schemas(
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
            .GetProperty("Features")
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
                    "Features": {
                      "Storage": {
                        "{{leafSegment}}": {
                          "ConnectionString": "Host=localhost;Database=features",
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
                    "Features": {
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
    public void should_bind_features_management_storage_and_providers_from_canonical_sections()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Headless:Features:IsDynamicFeatureStoreEnabled"] = "true",
                    ["Headless:Features:DynamicDefinitionsMemoryCacheExpiration"] = "00:01:00",
                    ["Headless:Features:Storage:Schema"] = "app_features",
                    ["Headless:Features:Storage:FeatureValuesProviderKeyMaxLength"] = "128",
                    ["Headless:Features:Storage:PostgreSql:ConnectionString"] = "Host=localhost;Database=features",
                    ["Headless:Features:Storage:PostgreSql:CommandTimeout"] = "00:01:30",
                }
            )
            .Build();

        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddHeadlessFeatures(setup =>
        {
            setup.ConfigureOptions();
            setup.ConfigureStorage();
            setup.UsePostgreSql();
        });

        using var provider = services.BuildServiceProvider();

        var mgmt = provider.GetRequiredService<IOptions<FeatureManagementOptions>>().Value;
        mgmt.IsDynamicFeatureStoreEnabled.Should().BeTrue();
        mgmt.DynamicDefinitionsMemoryCacheExpiration.Should().Be(TimeSpan.FromMinutes(1));

        var storage = provider.GetRequiredService<IOptions<FeaturesStorageOptions>>().Value;
        storage.Schema.Should().Be("app_features");
        storage.FeatureValuesProviderKeyMaxLength.Should().Be(128);

        var pg = provider.GetRequiredService<IOptions<PostgreSqlFeaturesOptions>>().Value;
        pg.ConnectionString.Should().Be("Host=localhost;Database=features");
        pg.CommandTimeout.Should().Be(TimeSpan.FromSeconds(90));
    }

    [Fact]
    public void should_bind_features_management_via_iconfiguration_and_sql_server_with_shared_connection_fallback()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Custom:Features:SaveStaticFeaturesToDatabase"] = "false",
                    ["Headless:Features:Storage:SqlServer:CommandTimeout"] = "00:00:55",
                }
            )
            .Build();

        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddSqlServerSql("Server=localhost;Database=shared");
        services.AddHeadlessFeatures(setup =>
        {
            setup.ConfigureOptions(configuration.GetSection("Custom:Features"));
            setup.UseSqlServer();
        });

        using var provider = services.BuildServiceProvider();

        provider
            .GetRequiredService<IOptions<FeatureManagementOptions>>()
            .Value.SaveStaticFeaturesToDatabase.Should()
            .BeFalse();

        var sql = provider.GetRequiredService<IOptions<SqlServerFeaturesOptions>>().Value;
        sql.ConnectionString.Should().Be("Server=localhost;Database=shared");
        sql.CommandTimeout.Should().Be(TimeSpan.FromSeconds(55));
    }

    [Fact]
    public void should_report_key_aware_validation_errors_and_preserve_bare_di_behavior()
    {
        var invalidConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Headless:Features:CrossApplicationsCommonLockKey"] = "",
                    ["Headless:Features:Storage:PostgreSql:CommandTimeout"] = "00:00:00",
                }
            )
            .Build();

        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(invalidConfig);
        services.AddHeadlessFeatures(setup =>
        {
            setup.ConfigureOptions();
            setup.UsePostgreSql();
        });

        using var provider = services.BuildServiceProvider();

        var mgmtAct = () => provider.GetRequiredService<IOptions<FeatureManagementOptions>>().Value;
        var mgmtEx = mgmtAct
            .Should()
            .Throw<OptionsValidationException>()
            .WithMessage("*Headless:Features:CrossApplicationsCommonLockKey*")
            .Which;
        mgmtEx.Failures.Should().ContainSingle();

        var pgAct = () => provider.GetRequiredService<IOptions<PostgreSqlFeaturesOptions>>().Value;
        pgAct
            .Should()
            .Throw<OptionsValidationException>()
            .WithMessage("*Headless:Features:Storage:PostgreSql:ConnectionString*")
            .WithMessage("*Headless:Features:Storage:PostgreSql:CommandTimeout*");

        var storageInvalidConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Headless:Features:Storage:FeatureValuesNameMaxLength"] = "0",
                }
            )
            .Build();

        var storageServices = new ServiceCollection();
        storageServices.AddSingleton<IConfiguration>(storageInvalidConfig);
        storageServices.AddHeadlessFeatures(setup =>
        {
            setup.ConfigureStorage();
            setup.UsePostgreSql("Host=localhost;Database=features");
        });
        using var storageProvider = storageServices.BuildServiceProvider();
        var storageAct = () => storageProvider.GetRequiredService<IOptions<FeaturesStorageOptions>>().Value;
        storageAct
            .Should()
            .Throw<OptionsValidationException>()
            .WithMessage("*Headless:Features:Storage:FeatureValuesNameMaxLength*");

        var bareServices = new ServiceCollection();
        bareServices.AddHeadlessFeatures(setup => setup.UsePostgreSql());
        using var bareProvider = bareServices.BuildServiceProvider();
        var bareAct = () => bareProvider.GetRequiredService<IOptions<PostgreSqlFeaturesOptions>>().Value;
        bareAct.Should().Throw<InvalidOperationException>().WithMessage("*AddPostgreSqlSql(connectionString)*");
    }

    [Fact]
    public void should_compose_storage_overrides_and_support_postgresql_reload_and_blank_connection_fail_fast()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Headless:Features:Storage:Schema"] = "from_config",
                    ["Headless:Features:Storage:PostgreSql:CommandTimeout"] = "00:00:45",
                }
            )
            .Build();

        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddPostgreSqlSql("Host=localhost;Database=shared");
        services.AddHeadlessFeatures(setup =>
        {
            setup.ConfigureStorage();
            setup.ConfigureStorage(options => options.FeatureValuesTableName = "custom_values");
            setup.UsePostgreSql();
        });

        using var provider = services.BuildServiceProvider();

        var storage = provider.GetRequiredService<IOptions<FeaturesStorageOptions>>().Value;
        storage.Schema.Should().Be("from_config");
        storage.FeatureValuesTableName.Should().Be("custom_values");

        var monitor = provider.GetRequiredService<IOptionsMonitor<PostgreSqlFeaturesOptions>>();
        monitor.CurrentValue.CommandTimeout.Should().Be(TimeSpan.FromSeconds(45));

        configuration["Headless:Features:Storage:PostgreSql:CommandTimeout"] = "00:02:00";
        configuration.Reload();

        monitor.CurrentValue.CommandTimeout.Should().Be(TimeSpan.FromMinutes(2));

        var blankConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Headless:Features:Storage:PostgreSql:ConnectionString"] = "",
                }
            )
            .Build();

        var blankServices = new ServiceCollection();
        blankServices.AddSingleton<IConfiguration>(blankConfig);
        blankServices.AddPostgreSqlSql("Host=localhost;Database=shared");
        blankServices.AddHeadlessFeatures(setup => setup.UsePostgreSql());

        using var blankProvider = blankServices.BuildServiceProvider();
        var blankAct = () => blankProvider.GetRequiredService<IOptions<PostgreSqlFeaturesOptions>>().Value;
        blankAct
            .Should()
            .Throw<OptionsValidationException>()
            .WithMessage("*Headless:Features:Storage:PostgreSql:ConnectionString*");
    }

    [Fact]
    public void should_bind_reload_and_validate_sqlite_features_options_across_setup_overloads()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Headless:Features:Storage:Sqlite:CommandTimeout"] = "00:00:45",
                    ["Custom:Sqlite:ConnectionString"] = "Data Source=custom-features.db",
                    ["Custom:Sqlite:CommandTimeout"] = "00:01:05",
                }
            )
            .Build();

        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddSqliteSql("Data Source=shared-features.db");
        services.AddHeadlessFeatures(setup => setup.UseSqlite());

        using (var provider = services.BuildServiceProvider())
        {
            var monitor = provider.GetRequiredService<IOptionsMonitor<SqliteFeaturesOptions>>();
            monitor.CurrentValue.ConnectionString.Should().Be("Data Source=shared-features.db");
            monitor.CurrentValue.CommandTimeout.Should().Be(TimeSpan.FromSeconds(45));

            configuration["Headless:Features:Storage:Sqlite:CommandTimeout"] = "00:02:00";
            configuration.Reload();
            monitor.CurrentValue.CommandTimeout.Should().Be(TimeSpan.FromMinutes(2));
        }

        var configServices = new ServiceCollection();
        configServices.AddHeadlessFeatures(setup => setup.UseSqlite(configuration.GetSection("Custom:Sqlite")));
        using (var provider = configServices.BuildServiceProvider())
        {
            var opts = provider.GetRequiredService<IOptions<SqliteFeaturesOptions>>().Value;
            opts.ConnectionString.Should().Be("Data Source=custom-features.db");
            opts.CommandTimeout.Should().Be(TimeSpan.FromSeconds(65));
        }

        var factoryServices = new ServiceCollection();
        factoryServices.AddSingleton("Data Source=di-features.db");
        factoryServices.AddHeadlessFeatures(setup =>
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
            var opts = provider.GetRequiredService<IOptions<SqliteFeaturesOptions>>().Value;
            opts.ConnectionString.Should().Be("Data Source=di-features.db");
            opts.CommandTimeout.Should().Be(TimeSpan.FromSeconds(50));
        }

        var invalidConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Headless:Features:Storage:Sqlite:CommandTimeout"] = "00:00:00",
                }
            )
            .Build();
        var invalidServices = new ServiceCollection();
        invalidServices.AddSingleton<IConfiguration>(invalidConfig);
        invalidServices.AddHeadlessFeatures(setup => setup.UseSqlite());
        using (var provider = invalidServices.BuildServiceProvider())
        {
            var act = () => provider.GetRequiredService<IOptions<SqliteFeaturesOptions>>().Value;
            act.Should()
                .Throw<OptionsValidationException>()
                .WithMessage("*Headless:Features:Storage:Sqlite:ConnectionString*")
                .WithMessage("*Headless:Features:Storage:Sqlite:CommandTimeout*");
        }

        var bareServices = new ServiceCollection();
        bareServices.AddHeadlessFeatures(setup => setup.UseSqlite());
        using (var provider = bareServices.BuildServiceProvider())
        {
            var act = () => provider.GetRequiredService<IOptions<SqliteFeaturesOptions>>().Value;
            act.Should().Throw<InvalidOperationException>().WithMessage("*AddSqliteSql(connectionString)*");
        }
    }
}
