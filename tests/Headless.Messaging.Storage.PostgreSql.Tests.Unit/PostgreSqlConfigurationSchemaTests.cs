// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text.Json;
using Headless.Messaging;
using Headless.Messaging.Storage.PostgreSql;
using Headless.Sql;
using Headless.Testing.Tests;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using NJsonSchema;
using Npgsql;

namespace Tests;

public sealed class PostgreSqlConfigurationSchemaTests : TestBase
{
    [Fact]
    public async Task should_validate_postgresql_schema_contents_defaults_and_payloads()
    {
        PostgreSqlOptions.SectionPath.Should().Be("Headless:Messaging:Storage:PostgreSql");

        var schemaPath = Path.Combine(
            _FindRepoRoot(),
            "src",
            "Headless.Messaging.Storage.PostgreSql",
            "ConfigurationSchema.json"
        );
        File.Exists(schemaPath).Should().BeTrue();

        var schemaJson = await File.ReadAllTextAsync(schemaPath, AbortToken);
        using var doc = JsonDocument.Parse(schemaJson);

        var props = doc
            .RootElement.GetProperty("properties")
            .GetProperty("Headless")
            .GetProperty("properties")
            .GetProperty("Messaging")
            .GetProperty("properties")
            .GetProperty("Storage")
            .GetProperty("properties")
            .GetProperty("PostgreSql")
            .GetProperty("properties");

        props.TryGetProperty("DataSource", out _).Should().BeFalse();
        props.GetProperty("EnableTransactionalInbox").GetProperty("default").GetBoolean().Should().BeTrue();
        props.GetProperty("LeaseHolderMaxLength").GetProperty("default").GetInt32().Should().Be(512);

        foreach (var property in props.EnumerateObject())
        {
            property.Value.GetProperty("description").GetString().Should().NotBeNullOrWhiteSpace();
        }

        var schema = await JsonSchema.FromJsonAsync(schemaJson, AbortToken);

        // Default section
        schema
            .Validate(
                """
                {
                  "Headless": {
                    "Messaging": {
                      "Storage": {
                        "PostgreSql": {
                          "ConnectionString": "Host=localhost;Database=orders",
                          "EnableTransactionalInbox": false,
                          "LeaseHolderMaxLength": 600
                        }
                      }
                    }
                  }
                }
                """
            )
            .Should()
            .BeEmpty();

        // Named outbox sub-section
        schema
            .Validate(
                """
                {
                  "Headless": {
                    "Messaging": {
                      "Storage": {
                        "PostgreSql": {
                          "billing": {
                            "ConnectionString": "Host=localhost;Database=billing",
                            "LeaseHolderMaxLength": 600
                          }
                        }
                      }
                    }
                  }
                }
                """
            )
            .Should()
            .BeEmpty();

        // Unknown scalar typo under default section must fail
        schema
            .Validate(
                """{ "Headless": { "Messaging": { "Storage": { "PostgreSql": { "LeaseHolderMaxLengthh": 600 } } } } }"""
            )
            .Should()
            .NotBeEmpty();

        // Unknown key inside named outbox sub-section must fail
        schema
            .Validate(
                """{ "Headless": { "Messaging": { "Storage": { "PostgreSql": { "billing": { "LeaseHolderMaxLengthh": 600 } } } } } }"""
            )
            .Should()
            .NotBeEmpty();

        // Invalid scalar type must fail
        schema
            .Validate(
                """{ "Headless": { "Messaging": { "Storage": { "PostgreSql": { "LeaseHolderMaxLength": "not-an-int" } } } } }"""
            )
            .Should()
            .NotBeEmpty();
    }

    [Fact]
    public async Task should_bind_default_and_named_postgresql_options_and_report_key_aware_errors()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Headless:Messaging:Storage:PostgreSql:ConnectionString"] = "Host=localhost;Database=orders",
                    ["Headless:Messaging:Storage:PostgreSql:EnableTransactionalInbox"] = "false",
                    ["Headless:Messaging:Storage:PostgreSql:LeaseHolderMaxLength"] = "600",
                    ["Headless:Messaging:Storage:PostgreSql:billing:ConnectionString"] =
                        "Host=localhost;Database=billing",
                }
            )
            .Build();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddHeadlessMessaging(setup =>
        {
            setup.UseInMemory();
            setup.UsePostgreSql();
            setup.AddOutbox("billing").UsePostgreSql();
        });

        await using var provider = services.BuildServiceProvider();
        var monitor = provider.GetRequiredService<IOptionsMonitor<PostgreSqlOptions>>();

        monitor.CurrentValue.ConnectionString.Should().Be("Host=localhost;Database=orders");
        monitor.CurrentValue.EnableTransactionalInbox.Should().BeFalse();
        monitor.CurrentValue.LeaseHolderMaxLength.Should().Be(600);

        var billingOptions = monitor.Get("Headless.Messaging.Outbox.1");
        billingOptions.ConnectionString.Should().Be("Host=localhost;Database=billing");
        // Named outbox must not inherit default section settings.
        billingOptions.LeaseHolderMaxLength.Should().Be(512);

        // Falls back to AddPostgreSqlSql when config omits ConnectionString while still binding other keys.
        var partialConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Headless:Messaging:Storage:PostgreSql:EnableTransactionalInbox"] = "false",
                }
            )
            .Build();

        var sharedServices = new ServiceCollection();
        sharedServices.AddLogging();
        sharedServices.AddSingleton<IConfiguration>(partialConfig);
        sharedServices.AddPostgreSqlSql("Host=localhost;Database=shared");
        sharedServices.AddHeadlessMessaging(setup =>
        {
            setup.UseInMemory();
            setup.UsePostgreSql();
        });

        await using var sharedProvider = sharedServices.BuildServiceProvider();
        var sharedOptions = sharedProvider.GetRequiredService<IOptions<PostgreSqlOptions>>().Value;
        sharedOptions.ConnectionString.Should().Be("Host=localhost;Database=shared");
        sharedOptions.EnableTransactionalInbox.Should().BeFalse();

        // Key-aware validation error on default and named outbox
        var invalidConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Headless:Messaging:Storage:PostgreSql:ConnectionString"] = "Host=localhost;Database=orders",
                    ["Headless:Messaging:Storage:PostgreSql:LeaseHolderMaxLength"] = "10",
                    ["Headless:Messaging:Storage:PostgreSql:billing:ConnectionString"] =
                        "Host=localhost;Database=billing",
                    ["Headless:Messaging:Storage:PostgreSql:billing:LeaseHolderMaxLength"] = "10",
                }
            )
            .Build();

        var invalidServices = new ServiceCollection();
        invalidServices.AddLogging();
        invalidServices.AddSingleton<IConfiguration>(invalidConfig);
        invalidServices.AddHeadlessMessaging(setup =>
        {
            setup.UseInMemory();
            setup.UsePostgreSql();
            setup.AddOutbox("billing").UsePostgreSql();
        });

        await using var invalidProvider = invalidServices.BuildServiceProvider();

        var defaultAct = () => invalidProvider.GetRequiredService<IOptions<PostgreSqlOptions>>().Value;
        defaultAct
            .Should()
            .Throw<OptionsValidationException>()
            .WithMessage("*Headless:Messaging:Storage:PostgreSql:LeaseHolderMaxLength*");

        var namedAct = () =>
            invalidProvider.GetRequiredService<IOptionsMonitor<PostgreSqlOptions>>().Get("Headless.Messaging.Outbox.1");
        namedAct
            .Should()
            .Throw<OptionsValidationException>()
            .WithMessage("*Headless:Messaging:Storage:PostgreSql:billing:LeaseHolderMaxLength*");
    }

    [Fact]
    public async Task should_reject_explicit_empty_connection_string_instead_of_falling_back_to_shared_sql()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Headless:Messaging:Storage:PostgreSql:ConnectionString"] = "",
                }
            )
            .Build();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddPostgreSqlSql("Host=localhost;Database=shared");
        services.AddHeadlessMessaging(setup =>
        {
            setup.UseInMemory();
            setup.UsePostgreSql();
        });

        await using var provider = services.BuildServiceProvider();
        var act = () => provider.GetRequiredService<IOptions<PostgreSqlOptions>>().Value;

        act.Should().Throw<OptionsValidationException>().WithMessage("*Headless:Messaging:Storage:PostgreSql*");
    }

    [Fact]
    public async Task should_allow_post_registration_data_source_configuration_without_shared_sql()
    {
        await using var dataSource = NpgsqlDataSource.Create("Host=localhost;Database=datasource");

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHeadlessMessaging(setup =>
        {
            setup.Options.Version = "v3";
            setup.UseInMemory();
            setup.UsePostgreSql();
        });
        services.Configure<PostgreSqlOptions>(options => options.DataSource = dataSource);

        await using var provider = services.BuildServiceProvider();
        var options = provider.GetRequiredService<IOptions<PostgreSqlOptions>>().Value;

        options.DataSource.Should().BeSameAs(dataSource);
        options.ConnectionString.Should().BeNull();
        options.Version.Should().Be("v3");
    }

    [Fact]
    public async Task should_fail_named_outbox_with_key_aware_error_when_connection_string_is_omitted()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Headless:Messaging:Storage:PostgreSql:ConnectionString"] = "Host=localhost;Database=orders",
                }
            )
            .Build();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddPostgreSqlSql("Host=localhost;Database=shared");
        services.AddHeadlessMessaging(setup =>
        {
            setup.UseInMemory();
            setup.UsePostgreSql();
            setup.AddOutbox("billing").UsePostgreSql();
        });

        await using var provider = services.BuildServiceProvider();
        var act = () =>
            provider.GetRequiredService<IOptionsMonitor<PostgreSqlOptions>>().Get("Headless.Messaging.Outbox.1");

        act.Should().Throw<OptionsValidationException>().WithMessage("*Headless:Messaging:Storage:PostgreSql:billing*");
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
