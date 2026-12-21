// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text.Json;
using Headless.Fencing;
using Headless.Fencing.PostgreSql;
using Headless.Fencing.Sqlite;
using Headless.Fencing.SqlServer;
using Headless.Sql;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using NJsonSchema;

namespace Tests;

public sealed class FencingConfigurationSchemaTests
{
    private readonly string _repoRoot = _FindRepoRoot();

    [Fact]
    public async Task should_validate_fencing_root_schema_and_payloads()
    {
        FencingOptions.SectionPath.Should().Be("Headless:Fencing");
        FencingStorageOptions.SectionPath.Should().Be("Headless:Fencing:Storage");

        var schemaJson = await _ReadSchemaAsync("Headless.Fencing");
        using var doc = JsonDocument.Parse(schemaJson);

        var props = doc
            .RootElement.GetProperty("properties")
            .GetProperty("Headless")
            .GetProperty("properties")
            .GetProperty("Fencing")
            .GetProperty("properties");

        props.GetProperty("MinimumLeaseDuration").GetProperty("default").GetString().Should().Be("00:00:01");
        props.GetProperty("MaximumLeaseDuration").GetProperty("default").GetString().Should().Be("1.00:00:00");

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
                    "Fencing": {
                      "MinimumLeaseDuration": "00:00:05",
                      "MaximumLeaseDuration": "02:00:00",
                      "TakeoverWarningThreshold": 3,
                      "Storage": { "Schema": "leases" }
                    }
                  }
                }
                """
            )
            .Should()
            .BeEmpty();

        schema.Validate("""{ "Headless": { "Fencing": { "UnknownSetting": 1 } } }""").Should().NotBeEmpty();
    }

    [Theory]
    [InlineData("Headless.Fencing.PostgreSql", "PostgreSql", PostgreSqlFencingOptions.SectionPath)]
    [InlineData("Headless.Fencing.SqlServer", "SqlServer", SqlServerFencingOptions.SectionPath)]
    [InlineData("Headless.Fencing.Sqlite", "Sqlite", SqliteFencingOptions.SectionPath)]
    public async Task should_validate_relational_fencing_provider_schemas(
        string packageName,
        string providerSegment,
        string expectedSectionPath
    )
    {
        expectedSectionPath.Should().Be($"Headless:Fencing:{providerSegment}");

        var schemaJson = await _ReadSchemaAsync(packageName);
        using var doc = JsonDocument.Parse(schemaJson);

        var props = doc
            .RootElement.GetProperty("properties")
            .GetProperty("Headless")
            .GetProperty("properties")
            .GetProperty("Fencing")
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
                    "Fencing": {
                      "{{providerSegment}}": {
                        "ConnectionString": "Host=localhost;Database=fencing",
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
            .Validate($$"""{ "Headless": { "Fencing": { "{{providerSegment}}": { "UnknownKey": 1 } } } }""")
            .Should()
            .NotBeEmpty();
    }

    [Fact]
    public void should_bind_fencing_options_storage_and_providers_via_parameterless_overloads()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Headless:Fencing:MinimumLeaseDuration"] = "00:00:05",
                    ["Headless:Fencing:MaximumLeaseDuration"] = "04:00:00",
                    ["Headless:Fencing:TakeoverWarningThreshold"] = "2",
                    ["Headless:Fencing:Storage:Schema"] = "fence_schema",
                    ["Headless:Fencing:PostgreSql:ConnectionString"] = "Host=localhost;Database=fence",
                    ["Headless:Fencing:PostgreSql:CommandTimeout"] = "00:00:45",
                }
            )
            .Build();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddHeadlessFencing(static setup =>
        {
            setup.ConfigureOptions();
            setup.ConfigureStorage();
            setup.UsePostgreSql();
        });

        using var provider = services.BuildServiceProvider();

        var opts = provider.GetRequiredService<IOptions<FencingOptions>>().Value;
        opts.MinimumLeaseDuration.Should().Be(TimeSpan.FromSeconds(5));
        opts.MaximumLeaseDuration.Should().Be(TimeSpan.FromHours(4));
        opts.TakeoverWarningThreshold.Should().Be(2);

        var storage = provider.GetRequiredService<IOptions<FencingStorageOptions>>().Value;
        storage.Schema.Should().Be("fence_schema");

        var pg = provider.GetRequiredService<IOptions<PostgreSqlFencingOptions>>().Value;
        pg.ConnectionString.Should().Be("Host=localhost;Database=fence");
        pg.CommandTimeout.Should().Be(TimeSpan.FromSeconds(45));
    }

    [Fact]
    public void should_report_configuration_key_when_parameterless_fencing_options_are_invalid()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Headless:Fencing:MinimumLeaseDuration"] = "00:00:00",
                    ["Headless:Fencing:SqlServer:CommandTimeout"] = "00:00:00",
                }
            )
            .Build();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddSqlServerSql("Server=localhost;Database=shared");
        services.AddHeadlessFencing(static setup =>
        {
            setup.ConfigureOptions();
            setup.UseSqlServer();
        });

        using var provider = services.BuildServiceProvider();

        var rootAct = () => provider.GetRequiredService<IOptions<FencingOptions>>().Value;
        rootAct
            .Should()
            .Throw<OptionsValidationException>()
            .Which.Failures.Should()
            .Contain(static f => f.Contains("Headless:Fencing:MinimumLeaseDuration", StringComparison.Ordinal));

        var sqlAct = () => provider.GetRequiredService<IOptions<SqlServerFencingOptions>>().Value;
        sqlAct
            .Should()
            .Throw<OptionsValidationException>()
            .Which.Failures.Should()
            .Contain(static f => f.Contains("Headless:Fencing:SqlServer:CommandTimeout", StringComparison.Ordinal));
    }

    [Fact]
    public void should_bind_sqlite_fencing_from_canonical_section_and_preserve_shared_fallback()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Headless:Fencing:Sqlite:CommandTimeout"] = "00:00:20",
                }
            )
            .Build();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddSqliteSql("Data Source=shared.db");
        services.AddHeadlessFencing(static setup => setup.UseSqlite());

        using var provider = services.BuildServiceProvider();
        var opts = provider.GetRequiredService<IOptions<SqliteFencingOptions>>().Value;
        opts.ConnectionString.Should().Be("Data Source=shared.db");
        opts.CommandTimeout.Should().Be(TimeSpan.FromSeconds(20));
    }

    [Fact]
    public void should_preserve_call_order_precedence_between_delegate_and_configuration_overloads()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Headless:Fencing:MinimumLeaseDuration"] = "00:00:15",
                    ["Headless:Fencing:TakeoverWarningThreshold"] = "7",
                }
            )
            .Build();

        // Action first, then parameterless ConfigureOptions() -> configuration overrides the earlier delegate.
        var configLast = new ServiceCollection();
        configLast.AddLogging();
        configLast.AddSingleton<IConfiguration>(configuration);
        configLast.AddHeadlessFencing(static setup =>
        {
            setup.ConfigureOptions(static o =>
            {
                o.MinimumLeaseDuration = TimeSpan.FromSeconds(3);
                o.TakeoverWarningThreshold = 2;
            });
            setup.ConfigureOptions();
            setup.UsePostgreSql("Host=localhost;Database=fence");
        });

        using (var provider = configLast.BuildServiceProvider())
        {
            var opts = provider.GetRequiredService<IOptions<FencingOptions>>().Value;
            opts.MinimumLeaseDuration.Should().Be(TimeSpan.FromSeconds(15));
            opts.TakeoverWarningThreshold.Should().Be(7);
        }

        // Explicit IConfiguration first, then Action -> delegate overrides configuration.
        var delegateLast = new ServiceCollection();
        delegateLast.AddLogging();
        delegateLast.AddHeadlessFencing(setup =>
        {
            setup.ConfigureOptions(configuration.GetSection(FencingOptions.SectionPath));
            setup.ConfigureOptions(static o => o.TakeoverWarningThreshold = 9);
            setup.UsePostgreSql("Host=localhost;Database=fence");
        });

        using (var provider = delegateLast.BuildServiceProvider())
        {
            var opts = provider.GetRequiredService<IOptions<FencingOptions>>().Value;
            opts.MinimumLeaseDuration.Should().Be(TimeSpan.FromSeconds(15));
            opts.TakeoverWarningThreshold.Should().Be(9);
        }
    }

    [Fact]
    public void should_report_configuration_key_for_invalid_storage_schema_and_partial_provider_section()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Headless:Fencing:Storage:Schema"] = "bad schema!",
                    ["Headless:Fencing:PostgreSql:CommandTimeout"] = "00:00:25",
                }
            )
            .Build();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddHeadlessFencing(static setup =>
        {
            setup.ConfigureStorage();
            setup.UsePostgreSql();
        });

        using var provider = services.BuildServiceProvider();

        var storageAct = () => provider.GetRequiredService<IOptions<FencingStorageOptions>>().Value;
        storageAct
            .Should()
            .Throw<OptionsValidationException>()
            .Which.Failures.Should()
            .Contain(static f => f.Contains("Headless:Fencing:Storage:Schema", StringComparison.Ordinal));

        var pgAct = () => provider.GetRequiredService<IOptions<PostgreSqlFencingOptions>>().Value;
        pgAct
            .Should()
            .Throw<OptionsValidationException>()
            .Which.Failures.Should()
            .Contain(static f => f.Contains("Headless:Fencing:PostgreSql:ConnectionString", StringComparison.Ordinal));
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
