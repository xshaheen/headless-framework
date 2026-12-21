// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.AuditLog;
using Headless.Hosting;
using Headless.Testing.Tests;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;

namespace Tests;

[Collection<PostgreSqlAuditLogFixture>]
public sealed class PostgreSqlAuditLogModelParityTests(PostgreSqlAuditLogFixture fixture) : TestBase
{
    private const string _Schema = "audit_log_pg_parity";

    [Fact]
    public async Task should_create_the_same_table_columns_and_indexes_the_ef_model_maps()
    {
        // given — the raw schema contribution and the EF mapping must agree name for name, or an application that
        // provisions with one and reads with the other fails at its first query
        await _DropSchemaAsync();
        using var host = _CreateHost();
        await host.StartAsync(AbortToken);
        await using var context = new ParityDbContext(
            new DbContextOptionsBuilder<ParityDbContext>().UseNpgsql(fixture.ConnectionString).Options,
            new AuditLogStorageOptions { Schema = _Schema }
        );

        // when — the schema runner's history table sits next to the audit table but is no part of the EF model
        var createdColumns = await _ReadPairsAsync(
            "SELECT table_name, column_name FROM information_schema.columns WHERE table_schema = @schema AND table_name <> 'headless_schema_history'"
        );
        var createdIndexes = await _ReadPairsAsync(
            "SELECT tablename, indexname FROM pg_indexes WHERE schemaname = @schema AND tablename <> 'headless_schema_history'"
        );
        var (mappedColumns, mappedIndexes) = _MappedObjects(context.Model);

        // then
        mappedColumns.Should().Contain("audit_log_entries.created_at");
        createdColumns.Should().BeEquivalentTo(mappedColumns);
        createdIndexes.Should().BeEquivalentTo(mappedIndexes);
    }

    private static (HashSet<string> Columns, HashSet<string> Indexes) _MappedObjects(IModel model)
    {
        var columns = new HashSet<string>(StringComparer.Ordinal);
        var indexes = new HashSet<string>(StringComparer.Ordinal);
        var entity = model.FindEntityType(typeof(AuditLogEntry))!;
        var tableName = entity.GetTableName()!;
        var table = StoreObjectIdentifier.Table(tableName, entity.GetSchema());

        foreach (var property in entity.GetProperties())
        {
            columns.Add($"{tableName}.{property.GetColumnName(table)}");
        }

        indexes.Add($"{tableName}.{entity.FindPrimaryKey()!.GetName()}");

        foreach (var index in entity.GetIndexes())
        {
            indexes.Add($"{tableName}.{index.GetDatabaseName()}");
        }

        return (columns, indexes);
    }

    private IHost _CreateHost()
    {
        var builder = Host.CreateApplicationBuilder(
            new HostApplicationBuilderSettings { EnvironmentName = Headless.EnvironmentNames.Test }
        );
        builder.Services.AddHeadlessAuditLog(setup =>
        {
            setup.ConfigureStorage(options => options.Schema = _Schema);
            setup.UsePostgreSql(fixture.ConnectionString);
        });

        builder.Services.AddDeployStepsOnStartup(o => o.Seed = false);
        return builder.Build();
    }

    private async Task _DropSchemaAsync()
    {
        await using var connection = new NpgsqlConnection(fixture.ConnectionString);
        await connection.OpenAsync(AbortToken);
        await using var command = new NpgsqlCommand($"""DROP SCHEMA IF EXISTS "{_Schema}" CASCADE;""", connection);
        await command.ExecuteNonQueryAsync(AbortToken);
    }

    private async Task<HashSet<string>> _ReadPairsAsync(string sql)
    {
        await using var connection = new NpgsqlConnection(fixture.ConnectionString);
        await connection.OpenAsync(AbortToken);
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("schema", _Schema);
        await using var reader = await command.ExecuteReaderAsync(AbortToken);
        var pairs = new HashSet<string>(StringComparer.Ordinal);

        while (await reader.ReadAsync(AbortToken))
        {
            pairs.Add($"{reader.GetString(0)}.{reader.GetString(1)}");
        }

        return pairs;
    }

    private sealed class ParityDbContext(DbContextOptions<ParityDbContext> options, AuditLogStorageOptions storage)
        : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.ConfigureHeadlessAuditLog(storage, HeadlessStorageNaming.ForProvider(Database.ProviderName));
        }
    }
}
