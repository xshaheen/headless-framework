// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text.Json;
using Headless.Sequences;
using Headless.Sequences.PostgreSql;
using Headless.Sequences.Sqlite;
using Headless.Sequences.SqlServer;
using Headless.Sql;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using NJsonSchema;

namespace Tests;

public sealed class SequencesConfigurationSchemaTests
{
    private readonly string _repoRoot = _FindRepoRoot();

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

        var schemaPath = Path.Combine(_repoRoot, "src", packageName, "ConfigurationSchema.json");
        File.Exists(schemaPath).Should().BeTrue();

        var schemaJson = await File.ReadAllTextAsync(schemaPath, TestContext.Current.CancellationToken);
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

        var schema = await JsonSchema.FromJsonAsync(schemaJson, TestContext.Current.CancellationToken);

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
