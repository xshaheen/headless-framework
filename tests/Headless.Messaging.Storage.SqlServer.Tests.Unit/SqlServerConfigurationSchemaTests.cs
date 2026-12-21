// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text.Json;
using Headless.Messaging;
using Headless.Messaging.Storage.SqlServer;
using Headless.Sql;
using Headless.Testing.Tests;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using NJsonSchema;

namespace Tests;

public sealed class SqlServerConfigurationSchemaTests : TestBase
{
    [Fact]
    public async Task should_validate_sql_server_schema_contents_defaults_and_payloads()
    {
        SqlServerOptions.SectionPath.Should().Be("Headless:Messaging:Storage:SqlServer");

        var schemaPath = Path.Combine(
            _FindRepoRoot(),
            "src",
            "Headless.Messaging.Storage.SqlServer",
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
            .GetProperty("SqlServer")
            .GetProperty("properties");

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
                        "SqlServer": {
                          "ConnectionString": "Server=localhost;Database=orders;TrustServerCertificate=True",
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
                        "SqlServer": {
                          "billing": {
                            "ConnectionString": "Server=localhost;Database=billing;TrustServerCertificate=True",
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
                """{ "Headless": { "Messaging": { "Storage": { "SqlServer": { "LeaseHolderMaxLengthh": 600 } } } } }"""
            )
            .Should()
            .NotBeEmpty();

        // Unknown key inside named outbox sub-section must fail
        schema
            .Validate(
                """{ "Headless": { "Messaging": { "Storage": { "SqlServer": { "billing": { "LeaseHolderMaxLengthh": 600 } } } } } }"""
            )
            .Should()
            .NotBeEmpty();

        // Invalid scalar type must fail
        schema
            .Validate(
                """{ "Headless": { "Messaging": { "Storage": { "SqlServer": { "LeaseHolderMaxLength": "not-an-int" } } } } }"""
            )
            .Should()
            .NotBeEmpty();
    }

    [Fact]
    public async Task should_bind_default_and_named_sql_server_options_and_report_key_aware_errors()
    {
        const string ordersConnection = "Server=localhost;Database=orders;TrustServerCertificate=True";
        const string billingConnection = "Server=localhost;Database=billing;TrustServerCertificate=True";

        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Headless:Messaging:Storage:SqlServer:ConnectionString"] = ordersConnection,
                    ["Headless:Messaging:Storage:SqlServer:EnableTransactionalInbox"] = "false",
                    ["Headless:Messaging:Storage:SqlServer:LeaseHolderMaxLength"] = "600",
                    ["Headless:Messaging:Storage:SqlServer:billing:ConnectionString"] = billingConnection,
                }
            )
            .Build();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddHeadlessMessaging(setup =>
        {
            setup.UseSqlServer();
            setup.AddOutbox("billing").UseSqlServer();
        });

        await using var provider = services.BuildServiceProvider();
        var monitor = provider.GetRequiredService<IOptionsMonitor<SqlServerOptions>>();

        monitor.CurrentValue.ConnectionString.Should().Be(ordersConnection);
        monitor.CurrentValue.EnableTransactionalInbox.Should().BeFalse();
        monitor.CurrentValue.LeaseHolderMaxLength.Should().Be(600);

        var billingOptions = monitor.Get("Headless.Messaging.Outbox.1");
        billingOptions.ConnectionString.Should().Be(billingConnection);
        // Named outbox must not inherit default section settings.
        billingOptions.LeaseHolderMaxLength.Should().Be(512);

        // Falls back to AddSqlServerSql when config omits ConnectionString while still binding other keys.
        const string sharedConnection = "Server=localhost;Database=shared;TrustServerCertificate=True";
        var partialConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Headless:Messaging:Storage:SqlServer:EnableTransactionalInbox"] = "false",
                }
            )
            .Build();

        var sharedServices = new ServiceCollection();
        sharedServices.AddLogging();
        sharedServices.AddSingleton<IConfiguration>(partialConfig);
        sharedServices.AddSqlServerSql(sharedConnection);
        sharedServices.AddHeadlessMessaging(setup => setup.UseSqlServer());

        await using var sharedProvider = sharedServices.BuildServiceProvider();
        var sharedOptions = sharedProvider.GetRequiredService<IOptions<SqlServerOptions>>().Value;
        sharedOptions.ConnectionString.Should().Be(sharedConnection);
        sharedOptions.EnableTransactionalInbox.Should().BeFalse();

        // Key-aware validation error on default and named outbox
        var invalidConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Headless:Messaging:Storage:SqlServer:ConnectionString"] = ordersConnection,
                    ["Headless:Messaging:Storage:SqlServer:LeaseHolderMaxLength"] = "10",
                    ["Headless:Messaging:Storage:SqlServer:billing:ConnectionString"] = billingConnection,
                    ["Headless:Messaging:Storage:SqlServer:billing:LeaseHolderMaxLength"] = "10",
                }
            )
            .Build();

        var invalidServices = new ServiceCollection();
        invalidServices.AddLogging();
        invalidServices.AddSingleton<IConfiguration>(invalidConfig);
        invalidServices.AddHeadlessMessaging(setup =>
        {
            setup.UseSqlServer();
            setup.AddOutbox("billing").UseSqlServer();
        });

        await using var invalidProvider = invalidServices.BuildServiceProvider();

        var defaultAct = () => invalidProvider.GetRequiredService<IOptions<SqlServerOptions>>().Value;
        defaultAct
            .Should()
            .Throw<OptionsValidationException>()
            .WithMessage("*Headless:Messaging:Storage:SqlServer:LeaseHolderMaxLength*");

        var namedAct = () =>
            invalidProvider.GetRequiredService<IOptionsMonitor<SqlServerOptions>>().Get("Headless.Messaging.Outbox.1");
        namedAct
            .Should()
            .Throw<OptionsValidationException>()
            .WithMessage("*Headless:Messaging:Storage:SqlServer:billing:LeaseHolderMaxLength*");
    }

    [Fact]
    public async Task should_reject_explicit_empty_connection_string_instead_of_falling_back_to_shared_sql()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Headless:Messaging:Storage:SqlServer:ConnectionString"] = "",
                }
            )
            .Build();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddSqlServerSql("Server=localhost;Database=shared;TrustServerCertificate=True");
        services.AddHeadlessMessaging(setup => setup.UseSqlServer());

        await using var provider = services.BuildServiceProvider();
        var act = () => provider.GetRequiredService<IOptions<SqlServerOptions>>().Value;

        act.Should().Throw<OptionsValidationException>().WithMessage("*Headless:Messaging:Storage:SqlServer*");
    }

    [Fact]
    public async Task should_allow_post_registration_connection_string_override_without_shared_sql()
    {
        const string configuredConnection = "Server=localhost;Database=post;TrustServerCertificate=True";

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHeadlessMessaging(setup =>
        {
            setup.Options.Version = "v3";
            setup.UseSqlServer();
        });
        services.Configure<SqlServerOptions>(options => options.ConnectionString = configuredConnection);

        await using var provider = services.BuildServiceProvider();
        var options = provider.GetRequiredService<IOptions<SqlServerOptions>>().Value;

        options.ConnectionString.Should().Be(configuredConnection);
        options.Version.Should().Be("v3");
    }

    [Fact]
    public async Task should_fail_named_outbox_with_key_aware_error_when_connection_string_is_omitted()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Headless:Messaging:Storage:SqlServer:ConnectionString"] =
                        "Server=localhost;Database=orders;TrustServerCertificate=True",
                }
            )
            .Build();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddSqlServerSql("Server=localhost;Database=shared;TrustServerCertificate=True");
        services.AddHeadlessMessaging(setup =>
        {
            setup.UseSqlServer();
            setup.AddOutbox("billing").UseSqlServer();
        });

        await using var provider = services.BuildServiceProvider();
        var act = () =>
            provider.GetRequiredService<IOptionsMonitor<SqlServerOptions>>().Get("Headless.Messaging.Outbox.1");

        act.Should().Throw<OptionsValidationException>().WithMessage("*Headless:Messaging:Storage:SqlServer:billing*");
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
