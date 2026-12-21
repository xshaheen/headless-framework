// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text.Json;
using Headless.AuditLog;
using Headless.AuditLog.PostgreSql;
using Headless.AuditLog.SqlServer;
using Headless.Sql;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using NJsonSchema;

namespace Tests;

public sealed class AuditLogConfigurationSchemaTests
{
    private readonly string _repoRoot = _FindRepoRoot();

    [Fact]
    public async Task should_validate_audit_log_core_schema_defaults_exclusions_and_payloads()
    {
        SetupAuditLog.OptionsSectionPath.Should().Be("Headless:AuditLog");
        AuditLogStorageOptions.SectionPath.Should().Be("Headless:AuditLog:Storage");

        var schemaPath = Path.Combine(_repoRoot, "src", "Headless.AuditLog", "ConfigurationSchema.json");
        File.Exists(schemaPath).Should().BeTrue();

        var schemaJson = await File.ReadAllTextAsync(schemaPath, TestContext.Current.CancellationToken);
        using var doc = JsonDocument.Parse(schemaJson);

        var auditLogSection = doc
            .RootElement.GetProperty("properties")
            .GetProperty("Headless")
            .GetProperty("properties")
            .GetProperty("AuditLog");

        var props = auditLogSection.GetProperty("properties");

        // Delegate properties are excluded.
        props.TryGetProperty(nameof(AuditLogOptions.SensitiveValueTransformer), out _).Should().BeFalse();
        props.TryGetProperty(nameof(AuditLogOptions.EntityFilter), out _).Should().BeFalse();
        props.TryGetProperty(nameof(AuditLogOptions.PropertyFilter), out _).Should().BeFalse();

        // Expected defaults.
        props.GetProperty("IsEnabled").GetProperty("default").GetBoolean().Should().BeTrue();
        props.GetProperty("AuditByDefault").GetProperty("default").GetBoolean().Should().BeFalse();
        props.GetProperty("SensitiveDataStrategy").GetProperty("default").GetString().Should().Be("Redact");
        props.GetProperty("CaptureErrorStrategy").GetProperty("default").GetString().Should().Be("Continue");
        props.GetProperty("MissingTransactionStrategy").GetProperty("default").GetString().Should().Be("Continue");

        var storageProps = props.GetProperty("Storage").GetProperty("properties");
        storageProps.GetProperty("Schema").GetProperty("default").GetString().Should().Be("headless");
        storageProps.GetProperty("AppendOnly").GetProperty("default").GetBoolean().Should().BeFalse();
        storageProps.GetProperty("PurgeAuthority").GetProperty("default").GetString().Should().Be("SessionSetting");
        storageProps.GetProperty("Partitioning").GetProperty("default").GetString().Should().Be("None");
        storageProps.GetProperty("PartitionMonthsAhead").GetProperty("default").GetInt32().Should().Be(3);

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
                    "AuditLog": {
                      "IsEnabled": true,
                      "AuditByDefault": true,
                      "SensitiveDataStrategy": "Exclude",
                      "CaptureErrorStrategy": "Throw",
                      "MissingTransactionStrategy": "Throw",
                      "SensitiveDataKeys": ["ssn"],
                      "Storage": {
                        "Schema": "compliance",
                        "TableName": "audit_entries",
                        "JsonColumnType": "Jsonb",
                        "AppendOnly": true,
                        "PurgeAuthority": "Owner",
                        "Partitioning": "Monthly",
                        "PartitionMonthsAhead": 6,
                        "MinimumRetention": "90.00:00:00"
                      }
                    }
                  }
                }
                """
            )
            .Should()
            .BeEmpty();

        // Unknown scalar key rejected.
        schema.Validate("""{ "Headless": { "AuditLog": { "IsEnabledd": true } } }""").Should().NotBeEmpty();

        // Unknown storage key rejected.
        schema.Validate("""{ "Headless": { "AuditLog": { "Storage": { "Schemaa": "x" } } } }""").Should().NotBeEmpty();

        // Invalid enum rejected.
        schema
            .Validate("""{ "Headless": { "AuditLog": { "SensitiveDataStrategy": "InvalidMode" } } }""")
            .Should()
            .NotBeEmpty();
    }

    [Theory]
    [InlineData(
        "Headless.AuditLog.Storage.PostgreSql",
        PostgreSqlAuditLogOptions.SectionPath,
        "Headless:AuditLog:Storage:PostgreSql",
        "PostgreSql"
    )]
    [InlineData(
        "Headless.AuditLog.Storage.SqlServer",
        SqlServerAuditLogOptions.SectionPath,
        "Headless:AuditLog:Storage:SqlServer",
        "SqlServer"
    )]
    public async Task should_validate_audit_log_relational_provider_schemas(
        string packageName,
        string actualSectionPath,
        string expectedSectionPath,
        string leafSegment
    )
    {
        actualSectionPath.Should().Be(expectedSectionPath);

        var schemaPath = Path.Combine(_repoRoot, "src", packageName, "ConfigurationSchema.json");
        File.Exists(schemaPath).Should().BeTrue();

        var schemaJson = await File.ReadAllTextAsync(schemaPath, TestContext.Current.CancellationToken);
        using var doc = JsonDocument.Parse(schemaJson);

        var props = doc
            .RootElement.GetProperty("properties")
            .GetProperty("Headless")
            .GetProperty("properties")
            .GetProperty("AuditLog")
            .GetProperty("properties")
            .GetProperty("Storage")
            .GetProperty("properties")
            .GetProperty(leafSegment)
            .GetProperty("properties");

        props.GetProperty("CommandTimeout").GetProperty("default").GetString().Should().Be("00:00:30");
        props.GetProperty("ConnectionString").GetProperty("default").GetString().Should().Be("");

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
                    "AuditLog": {
                      "Storage": {
                        "{{leafSegment}}": {
                          "ConnectionString": "Host=localhost;Database=audit",
                          "CommandTimeout": "00:01:00"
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
                    "AuditLog": {
                      "Storage": {
                        "{{leafSegment}}": {
                          "CommandTimeoutt": "00:01:00"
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
    public void should_bind_audit_log_options_and_storage_from_canonical_sections_and_compose_in_call_order()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Headless:AuditLog:AuditByDefault"] = "true",
                    ["Headless:AuditLog:CaptureErrorStrategy"] = "Throw",
                    ["Headless:AuditLog:Storage:Schema"] = "compliance",
                    ["Headless:AuditLog:Storage:PartitionMonthsAhead"] = "6",
                    ["Headless:AuditLog:Storage:PostgreSql:ConnectionString"] = "Host=localhost;Database=audit",
                    ["Headless:AuditLog:Storage:PostgreSql:CommandTimeout"] = "00:01:15",
                }
            )
            .Build();

        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddHeadlessAuditLog(setup =>
        {
            setup.ConfigureOptions();
            setup.ConfigureStorage();
            setup.ConfigureStorage(options => options.TableName = "custom_audit");
            setup.UsePostgreSql();
        });

        using var provider = services.BuildServiceProvider();

        var coreOptions = provider.GetRequiredService<IOptions<AuditLogOptions>>().Value;
        coreOptions.AuditByDefault.Should().BeTrue();
        coreOptions.CaptureErrorStrategy.Should().Be(CaptureErrorStrategy.Throw);

        var storageOptions = provider.GetRequiredService<IOptions<AuditLogStorageOptions>>().Value;
        storageOptions.Schema.Should().Be("compliance");
        storageOptions.PartitionMonthsAhead.Should().Be(6);
        storageOptions.TableName.Should().Be("custom_audit");

        var pgOptions = provider.GetRequiredService<IOptions<PostgreSqlAuditLogOptions>>().Value;
        pgOptions.ConnectionString.Should().Be("Host=localhost;Database=audit");
        pgOptions.CommandTimeout.Should().Be(TimeSpan.FromSeconds(75));
    }

    [Fact]
    public void should_bind_audit_log_options_via_iconfiguration_and_service_provider_overloads()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal) { ["Custom:Audit:IsEnabled"] = "false" }
            )
            .Build();

        var services = new ServiceCollection();
        services.AddSingleton(new StrategyHolder(CaptureErrorStrategy.Throw));
        services.AddHeadlessAuditLog(setup =>
        {
            setup.ConfigureOptions(configuration.GetSection("Custom:Audit"));
            setup.ConfigureOptions(
                (options, sp) => options.CaptureErrorStrategy = sp.GetRequiredService<StrategyHolder>().Strategy
            );
            setup.UsePostgreSql("Host=localhost;Database=audit");
        });

        using var provider = services.BuildServiceProvider();
        var options = provider.GetRequiredService<IOptions<AuditLogOptions>>().Value;

        options.IsEnabled.Should().BeFalse();
        options.CaptureErrorStrategy.Should().Be(CaptureErrorStrategy.Throw);
    }

    [Fact]
    public void should_combine_postgresql_config_section_timeout_with_shared_connection_and_support_reload()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Headless:AuditLog:Storage:PostgreSql:CommandTimeout"] = "00:00:45",
                }
            )
            .Build();

        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddPostgreSqlSql("Host=localhost;Database=shared");
        services.AddHeadlessAuditLog(setup => setup.UsePostgreSql());

        using var provider = services.BuildServiceProvider();
        var monitor = provider.GetRequiredService<IOptionsMonitor<PostgreSqlAuditLogOptions>>();

        monitor.CurrentValue.ConnectionString.Should().Be("Host=localhost;Database=shared");
        monitor.CurrentValue.CommandTimeout.Should().Be(TimeSpan.FromSeconds(45));

        configuration["Headless:AuditLog:Storage:PostgreSql:CommandTimeout"] = "00:02:00";
        configuration.Reload();

        monitor.CurrentValue.CommandTimeout.Should().Be(TimeSpan.FromMinutes(2));
    }

    [Fact]
    public void should_bind_sql_server_from_canonical_section_and_fall_back_to_shared_connection()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Headless:AuditLog:Storage:SqlServer:CommandTimeout"] = "00:00:50",
                }
            )
            .Build();

        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddSqlServerSql("Server=localhost;Database=shared");
        services.AddHeadlessAuditLog(setup => setup.UseSqlServer());

        using var provider = services.BuildServiceProvider();
        var options = provider.GetRequiredService<IOptions<SqlServerAuditLogOptions>>().Value;

        options.ConnectionString.Should().Be("Server=localhost;Database=shared");
        options.CommandTimeout.Should().Be(TimeSpan.FromSeconds(50));
    }

    [Fact]
    public void should_report_key_aware_validation_errors_for_invalid_audit_log_sections()
    {
        var pgConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Headless:AuditLog:Storage:PostgreSql:CommandTimeout"] = "00:00:00",
                }
            )
            .Build();

        var pgServices = new ServiceCollection();
        pgServices.AddSingleton<IConfiguration>(pgConfig);
        pgServices.AddHeadlessAuditLog(setup => setup.UsePostgreSql());

        using var pgProvider = pgServices.BuildServiceProvider();
        var pgAct = () => pgProvider.GetRequiredService<IOptions<PostgreSqlAuditLogOptions>>().Value;

        pgAct
            .Should()
            .Throw<OptionsValidationException>()
            .WithMessage("*Headless:AuditLog:Storage:PostgreSql:ConnectionString*")
            .WithMessage("*Headless:AuditLog:Storage:PostgreSql:CommandTimeout*");

        var sqlConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Headless:AuditLog:Storage:SqlServer:CommandTimeout"] = "00:00:00",
                }
            )
            .Build();

        var sqlServices = new ServiceCollection();
        sqlServices.AddSingleton<IConfiguration>(sqlConfig);
        sqlServices.AddHeadlessAuditLog(setup => setup.UseSqlServer());

        using var sqlProvider = sqlServices.BuildServiceProvider();
        var sqlAct = () => sqlProvider.GetRequiredService<IOptions<SqlServerAuditLogOptions>>().Value;

        sqlAct
            .Should()
            .Throw<OptionsValidationException>()
            .WithMessage("*Headless:AuditLog:Storage:SqlServer:ConnectionString*")
            .WithMessage("*Headless:AuditLog:Storage:SqlServer:CommandTimeout*");

        var storageConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Headless:AuditLog:Storage:PartitionMonthsAhead"] = "999",
                }
            )
            .Build();

        var storageServices = new ServiceCollection();
        storageServices.AddSingleton<IConfiguration>(storageConfig);
        storageServices.AddHeadlessAuditLog(setup =>
        {
            setup.ConfigureStorage();
            setup.UsePostgreSql("Host=localhost;Database=audit");
        });

        using var storageProvider = storageServices.BuildServiceProvider();
        var storageAct = () => storageProvider.GetRequiredService<IOptions<AuditLogStorageOptions>>().Value;

        storageAct
            .Should()
            .Throw<OptionsValidationException>()
            .WithMessage("*Headless:AuditLog:Storage:PartitionMonthsAhead*");

        var coreConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Headless:AuditLog:SensitiveDataStrategy"] = "Transform",
                }
            )
            .Build();

        var coreServices = new ServiceCollection();
        coreServices.AddSingleton<IConfiguration>(coreConfig);
        coreServices.AddHeadlessAuditLog(setup =>
        {
            setup.ConfigureOptions();
            setup.UsePostgreSql("Host=localhost;Database=audit");
        });

        using var coreProvider = coreServices.BuildServiceProvider();
        var coreAct = () => coreProvider.GetRequiredService<IOptions<AuditLogOptions>>().Value;

        var coreEx = coreAct
            .Should()
            .Throw<OptionsValidationException>()
            .WithMessage("*Headless:AuditLog:SensitiveValueTransformer*")
            .Which;
        coreEx.Failures.Should().ContainSingle();
    }

    [Fact]
    public void should_fail_fast_when_connection_string_is_explicitly_blank_even_with_shared_connection()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Headless:AuditLog:Storage:PostgreSql:ConnectionString"] = "",
                }
            )
            .Build();

        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddPostgreSqlSql("Host=localhost;Database=shared");
        services.AddHeadlessAuditLog(setup => setup.UsePostgreSql());

        using var provider = services.BuildServiceProvider();
        var act = () => provider.GetRequiredService<IOptions<PostgreSqlAuditLogOptions>>().Value;

        act.Should()
            .Throw<OptionsValidationException>()
            .WithMessage("*Headless:AuditLog:Storage:PostgreSql:ConnectionString*");
    }

    [Fact]
    public void should_surface_mismatched_shared_connection_factory_when_section_omits_connection_string()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Headless:AuditLog:Storage:PostgreSql:CommandTimeout"] = "00:00:45",
                }
            )
            .Build();

        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddSqlServerSql("Server=localhost;Database=wrong");
        services.AddHeadlessAuditLog(setup => setup.UsePostgreSql());

        using var provider = services.BuildServiceProvider();
        var act = () => provider.GetRequiredService<IOptions<PostgreSqlAuditLogOptions>>().Value;

        act.Should().Throw<InvalidOperationException>().WithMessage("*NpgsqlConnectionFactory*");
    }

    [Fact]
    public void should_preserve_bare_di_shared_connection_and_missing_connection_behavior()
    {
        var pgServices = new ServiceCollection();
        pgServices.AddPostgreSqlSql("Host=localhost;Database=shared");
        pgServices.AddHeadlessAuditLog(setup => setup.UsePostgreSql());

        using var pgProvider = pgServices.BuildServiceProvider();
        pgProvider
            .GetRequiredService<IOptions<PostgreSqlAuditLogOptions>>()
            .Value.ConnectionString.Should()
            .Be("Host=localhost;Database=shared");

        var missingPgServices = new ServiceCollection();
        missingPgServices.AddHeadlessAuditLog(setup => setup.UsePostgreSql());

        using var missingPgProvider = missingPgServices.BuildServiceProvider();
        var missingPgAct = () => missingPgProvider.GetRequiredService<IOptions<PostgreSqlAuditLogOptions>>().Value;
        missingPgAct.Should().Throw<InvalidOperationException>().WithMessage("*AddPostgreSqlSql(connectionString)*");

        var missingSqlServices = new ServiceCollection();
        missingSqlServices.AddHeadlessAuditLog(setup => setup.UseSqlServer());

        using var missingSqlProvider = missingSqlServices.BuildServiceProvider();
        var missingSqlAct = () => missingSqlProvider.GetRequiredService<IOptions<SqlServerAuditLogOptions>>().Value;
        missingSqlAct.Should().Throw<InvalidOperationException>().WithMessage("*AddSqlServerSql(connectionString)*");
    }

    private sealed record StrategyHolder(CaptureErrorStrategy Strategy);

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
