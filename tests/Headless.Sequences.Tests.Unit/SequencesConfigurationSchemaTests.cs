// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text.Json;
using Headless.Sequences;
using Headless.Sequences.PostgreSql;
using Headless.Sequences.Sqlite;
using Headless.Sequences.SqlServer;
using Headless.Sql;
using Headless.Testing.Tests;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using NJsonSchema;

namespace Tests;

public sealed class SequencesConfigurationSchemaTests : TestBase
{
    [Fact]
    public async Task should_validate_sequences_root_schema_and_payloads()
    {
        SequencesOptions.SectionPath.Should().Be("Headless:Sequences");

        var schemaPath = RepositoryFiles.FullPath("src/Headless.Sequences/ConfigurationSchema.json");
        var schemaJson = await File.ReadAllTextAsync(schemaPath, AbortToken);
        using var doc = JsonDocument.Parse(schemaJson);

        var props = doc
            .RootElement.GetProperty("properties")
            .GetProperty("Headless")
            .GetProperty("properties")
            .GetProperty("Sequences")
            .GetProperty("properties");
        var policyProps = props.GetProperty("DefaultPolicy").GetProperty("properties");

        props.GetProperty("MaxCachedBlocks").GetProperty("default").GetInt32().Should().Be(10_000);
        policyProps.GetProperty("Mode").GetProperty("default").GetString().Should().Be("Fast");

        foreach (var property in props.EnumerateObject().Concat(policyProps.EnumerateObject()))
        {
            property.Value.GetProperty("description").GetString().Should().NotBeNullOrWhiteSpace(property.Name);
        }

        var schema = await JsonSchema.FromJsonAsync(schemaJson, AbortToken);

        schema
            .Validate(
                """
                {
                  "Headless": {
                    "Sequences": {
                      "Policies": {
                        "invoice": { "Mode": "GapFree", "Format": "INV-{yyyy}-{seq:D6}", "Reset": "Year" }
                      }
                    }
                  }
                }
                """
            )
            .Should()
            .BeEmpty();
        schema.Validate("""{ "Headless": { "Sequences": { "UnknownSetting": 1 } } }""").Should().NotBeEmpty();
        // Binding ignores a time zone, so the schema must not offer one.
        schema
            .Validate("""{ "Headless": { "Sequences": { "DefaultPolicy": { "TimeZone": "UTC" } } } }""")
            .Should()
            .NotBeEmpty();
        schema
            .Validate("""{ "Headless": { "Sequences": { "Policies": { "invoice": { "TimeZone": "UTC" } } } } }""")
            .Should()
            .NotBeEmpty();
    }

    [Fact]
    public void should_bind_policies_via_parameterless_configure_options()
    {
        // given
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Headless:Sequences:Policies:invoice:Mode"] = "GapFree",
                    ["Headless:Sequences:Policies:invoice:Format"] = "INV-{yyyy}-{seq:D6}",
                    ["Headless:Sequences:Policies:invoice:Reset"] = "Year",
                }
            )
            .Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddHeadlessSequences(static setup =>
        {
            setup.ConfigureOptions();
            setup.UsePostgreSql("Host=localhost;Database=seq");
        });

        // when
        using var provider = services.BuildServiceProvider();
        var options = provider.GetRequiredService<IOptions<SequencesOptions>>().Value;

        // then
        options.Policies.Should().ContainSingle();
        options
            .Policies["invoice"]
            .Should()
            .Be(
                new SequencePolicy
                {
                    Mode = SequenceMode.GapFree,
                    Format = "INV-{yyyy}-{seq:D6}",
                    Reset = SequenceReset.Year,
                }
            );
    }

    [Fact]
    public void should_report_configuration_key_when_parameterless_sequences_options_are_invalid()
    {
        // given
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Headless:Sequences:MaxCachedBlocks"] = "0",
                    ["Headless:Sequences:DefaultPolicy:Step"] = "0",
                }
            )
            .Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddHeadlessSequences(static setup =>
        {
            setup.ConfigureOptions();
            setup.UsePostgreSql("Host=localhost;Database=seq");
        });
        using var provider = services.BuildServiceProvider();

        // when
        var act = () => provider.GetRequiredService<IOptions<SequencesOptions>>().Value;

        // then
        act.Should()
            .Throw<OptionsValidationException>()
            .Which.Failures.Should()
            .Contain(static f => f.Contains("Headless:Sequences:MaxCachedBlocks", StringComparison.Ordinal))
            .And.Contain(static f => f.Contains("Headless:Sequences:DefaultPolicy:Step", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("Headless.Sequences.PostgreSql", "PostgreSql", PostgreSqlSequencesOptions.SectionPath, "sequences")]
    [InlineData("Headless.Sequences.SqlServer", "SqlServer", SqlServerSequencesOptions.SectionPath, "Sequences")]
    [InlineData("Headless.Sequences.Sqlite", "Sqlite", SqliteSequencesOptions.SectionPath, "sequences")]
    public async Task should_validate_relational_sequences_provider_schemas(
        string packageName,
        string providerSegment,
        string expectedSectionPath,
        string expectedDefaultTableName
    )
    {
        expectedSectionPath.Should().Be($"Headless:Sequences:{providerSegment}");

        var schemaPath = RepositoryFiles.FullPath($"src/{packageName}/ConfigurationSchema.json");
        File.Exists(schemaPath).Should().BeTrue();

        var schemaJson = await File.ReadAllTextAsync(schemaPath, AbortToken);
        using var doc = JsonDocument.Parse(schemaJson);

        var props = doc
            .RootElement.GetProperty("properties")
            .GetProperty("Headless")
            .GetProperty("properties")
            .GetProperty("Sequences")
            .GetProperty("properties")
            .GetProperty(providerSegment)
            .GetProperty("properties");

        props.GetProperty("CommandTimeout").GetProperty("default").GetString().Should().Be("00:00:30");
        props.GetProperty("Schema").GetProperty("default").GetString().Should().Be("headless");
        props.GetProperty("TableName").GetProperty("default").GetString().Should().Be(expectedDefaultTableName);

        foreach (var property in props.EnumerateObject())
        {
            property.Value.GetProperty("description").GetString().Should().NotBeNullOrWhiteSpace(property.Name);
        }

        var schema = await JsonSchema.FromJsonAsync(schemaJson, AbortToken);

        schema
            .Validate(
                $$"""
                {
                  "Headless": {
                    "Sequences": {
                      "{{providerSegment}}": {
                        "ConnectionString": "Host=localhost;Database=seq",
                        "CommandTimeout": "00:00:45",
                        "Schema": "app",
                        "TableName": "counters"
                      }
                    }
                  }
                }
                """
            )
            .Should()
            .BeEmpty();

        schema
            .Validate($$"""{ "Headless": { "Sequences": { "{{providerSegment}}": { "BadField": 1 } } } }""")
            .Should()
            .NotBeEmpty();
    }

    [Fact]
    public void should_bind_sequences_providers_via_parameterless_overloads_and_combine_with_shared_connection()
    {
        // PostgreSQL: bind full canonical section directly without AddPostgreSqlSql
        var pgConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Headless:Sequences:PostgreSql:ConnectionString"] = "Host=localhost;Database=seq",
                    ["Headless:Sequences:PostgreSql:Schema"] = "billing",
                    ["Headless:Sequences:PostgreSql:TableName"] = "doc_numbers",
                }
            )
            .Build();

        var pgServices = new ServiceCollection();
        pgServices.AddLogging();
        pgServices.AddSingleton<IConfiguration>(pgConfig);
        pgServices.AddHeadlessSequences(static setup => setup.UsePostgreSql());

        using (var provider = pgServices.BuildServiceProvider())
        {
            var opts = provider.GetRequiredService<IOptions<PostgreSqlSequencesOptions>>().Value;
            opts.ConnectionString.Should().Be("Host=localhost;Database=seq");
            opts.Schema.Should().Be("billing");
            opts.TableName.Should().Be("doc_numbers");
        }

        // SQL Server: combine shared connection with TableName override from canonical section
        var sqlConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Headless:Sequences:SqlServer:TableName"] = "DocCounters",
                }
            )
            .Build();

        var sqlServices = new ServiceCollection();
        sqlServices.AddLogging();
        sqlServices.AddSingleton<IConfiguration>(sqlConfig);
        sqlServices.AddSqlServerSql("Server=localhost;Database=shared");
        sqlServices.AddHeadlessSequences(static setup => setup.UseSqlServer());

        using (var provider = sqlServices.BuildServiceProvider())
        {
            var opts = provider.GetRequiredService<IOptions<SqlServerSequencesOptions>>().Value;
            opts.ConnectionString.Should().Be("Server=localhost;Database=shared");
            opts.TableName.Should().Be("DocCounters");
        }

        // SQLite: invalid canonical section reports key-aware validation error
        var sqliteConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Headless:Sequences:Sqlite:CommandTimeout"] = "00:00:00",
                }
            )
            .Build();

        var sqliteServices = new ServiceCollection();
        sqliteServices.AddLogging();
        sqliteServices.AddSingleton<IConfiguration>(sqliteConfig);
        sqliteServices.AddSqliteSql("Data Source=seq.db");
        sqliteServices.AddHeadlessSequences(static setup => setup.UseSqlite());

        using (var provider = sqliteServices.BuildServiceProvider())
        {
            var act = () => provider.GetRequiredService<IOptions<SqliteSequencesOptions>>().Value;
            act.Should()
                .Throw<OptionsValidationException>()
                .Which.Failures.Should()
                .Contain(static f => f.Contains("Headless:Sequences:Sqlite:CommandTimeout", StringComparison.Ordinal));
        }
    }
}
