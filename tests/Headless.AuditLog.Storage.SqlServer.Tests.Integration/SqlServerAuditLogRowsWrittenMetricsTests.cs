// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Diagnostics.Metrics;
using Headless.AuditLog;
using Headless.EntityFramework;
using Headless.Hosting;
using Headless.Testing.Tests;
using Headless.UnitOfWork;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Tests;

/// <summary>
/// Drives the rows-written counter of raw SQL Server storage through a real <see cref="HeadlessDbContext"/> and the
/// units of work begun on it.
/// </summary>
[Collection<SqlServerAuditLogFixture>]
public sealed class SqlServerAuditLogRowsWrittenMetricsTests(SqlServerAuditLogFixture fixture) : TestBase
{
    private const string _AuditSchema = "audit_log_mssql_metrics";
    private const string _Storage = "sqlserver";

    [Fact]
    public async Task should_count_two_explicit_events_when_their_unit_commits()
    {
        // given
        using var host = await _StartHostAsync();
        using var capture = new AuditLogMeterCapture(host.Services.GetRequiredService<IMeterFactory>());
        await using var scope = host.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<SqlServerMetricsAuditDbContext>();
        var auditLog = scope.ServiceProvider.GetRequiredService<IAuditLog<SqlServerMetricsAuditDbContext>>();
        var factory = scope.ServiceProvider.GetRequiredService<IUnitOfWorkFactory>();
        long countedBeforeCommit = -1;

        // when
        await factory.RunAsync(
            db,
            async (_, ct) =>
            {
                await auditLog.LogAsync(new AuditLogWriteRequest { Action = "metrics.first" }, ct);
                await auditLog.LogAsync(new AuditLogWriteRequest { Action = "metrics.second" }, ct);
                countedBeforeCommit = capture.Total;
            },
            AbortToken
        );

        // then
        countedBeforeCommit.Should().Be(0);
        capture.Total.Should().Be(2);
        capture.Storages.Should().OnlyContain(storage => storage == _Storage);
        (await _CountAuditRowsAsync()).Should().Be(2);
    }

    [Fact]
    public async Task should_count_nothing_when_the_unit_rolls_back()
    {
        // given
        using var host = await _StartHostAsync();
        using var capture = new AuditLogMeterCapture(host.Services.GetRequiredService<IMeterFactory>());
        await using var scope = host.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<SqlServerMetricsAuditDbContext>();
        var auditLog = scope.ServiceProvider.GetRequiredService<IAuditLog<SqlServerMetricsAuditDbContext>>();
        var factory = scope.ServiceProvider.GetRequiredService<IUnitOfWorkFactory>();

        // when
        await using (var unit = await factory.BeginAsync(db, AbortToken))
        {
            await auditLog.LogAsync(new AuditLogWriteRequest { Action = "metrics.first" }, AbortToken);
            db.Notes.Add(new SqlServerMetricsAuditedNote { Id = Guid.NewGuid(), Title = "rolled back" });
            await db.SaveChangesAsync(AbortToken);
            await unit.RollbackAsync();
        }

        // then
        capture.Total.Should().Be(0);
        (await _CountAuditRowsAsync()).Should().Be(0);
    }

    [Fact]
    public async Task should_count_a_captured_row_when_the_save_commits()
    {
        // given
        using var host = await _StartHostAsync();
        using var capture = new AuditLogMeterCapture(host.Services.GetRequiredService<IMeterFactory>());
        await using var scope = host.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<SqlServerMetricsAuditDbContext>();

        // when
        db.Notes.Add(new SqlServerMetricsAuditedNote { Id = Guid.NewGuid(), Title = "saved" });
        await db.SaveChangesAsync(AbortToken);

        // then
        capture.Total.Should().Be(1);
        capture.Storages.Should().OnlyContain(storage => storage == _Storage);
    }

    [Fact]
    public async Task should_count_a_captured_row_when_a_synchronous_save_commits()
    {
        // given
        using var host = await _StartHostAsync();
        using var capture = new AuditLogMeterCapture(host.Services.GetRequiredService<IMeterFactory>());
        await using var scope = host.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<SqlServerMetricsAuditDbContext>();

        // when
        db.Notes.Add(new SqlServerMetricsAuditedNote { Id = Guid.NewGuid(), Title = "saved" });
        db.SaveChanges();

        // then
        capture.Total.Should().Be(1);
    }

    [Fact]
    public async Task should_not_count_rows_committed_by_a_transaction_begun_outside_a_unit()
    {
        // given
        using var host = await _StartHostAsync();
        using var capture = new AuditLogMeterCapture(host.Services.GetRequiredService<IMeterFactory>());
        await using var scope = host.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<SqlServerMetricsAuditDbContext>();
        var auditLog = scope.ServiceProvider.GetRequiredService<IAuditLog<SqlServerMetricsAuditDbContext>>();

        // when
        await using (var transaction = await db.Database.BeginTransactionAsync(AbortToken))
        {
            await auditLog.LogAsync(new AuditLogWriteRequest { Action = "metrics.outside_unit" }, AbortToken);
            await transaction.CommitAsync(AbortToken);
        }

        // then
        (await _CountAuditRowsAsync())
            .Should()
            .Be(1);
        capture.Total.Should().Be(0);
    }

    [Fact]
    public async Task should_count_a_standalone_write_once_it_commits()
    {
        // given
        using var host = await _StartHostAsync();
        using var capture = new AuditLogMeterCapture(host.Services.GetRequiredService<IMeterFactory>());
        var writer = host.Services.GetRequiredService<IAuditLogWriter<SqlServerMetricsAuditDbContext>>();

        // when
        await writer.WriteAsync(new AuditLogWriteRequest { Action = "metrics.standalone" }, AbortToken);

        // then
        capture.Total.Should().Be(1);
        capture.Storages.Should().OnlyContain(storage => storage == _Storage);
    }

    private async Task<IHost> _StartHostAsync()
    {
        await _ExecuteAsync(
            $"""
            DROP TABLE IF EXISTS [{_AuditSchema}].[AuditLogEntries];
            DROP TABLE IF EXISTS [{_AuditSchema}].[headless_schema_history];
            DROP SCHEMA IF EXISTS [{_AuditSchema}];
            DROP TABLE IF EXISTS [{SqlServerMetricsAuditDbContext.Schema}].[Notes];
            DROP SCHEMA IF EXISTS [{SqlServerMetricsAuditDbContext.Schema}];
            """
        );

        var builder = Host.CreateApplicationBuilder();
        builder.Services.AddHeadlessDbContext<SqlServerMetricsAuditDbContext>(options =>
            options.UseSqlServer(fixture.ConnectionString)
        );
        builder.Services.AddHeadlessAuditLog(setup =>
        {
            setup.ConfigureStorage(options => options.Schema = _AuditSchema);
            setup.UseSqlServer(fixture.ConnectionString);
        });
        builder.Services.AddDeployStepsOnStartup(o => o.Seed = false);
        var host = builder.Build();
        await host.StartAsync(AbortToken);

        await using var scope = host.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<SqlServerMetricsAuditDbContext>();
        await db.GetService<IRelationalDatabaseCreator>().CreateTablesAsync(AbortToken);

        return host;
    }

    private async Task<int> _CountAuditRowsAsync()
    {
        // A fresh connection sees only committed rows.
        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync(AbortToken);
        await using var command = new SqlCommand(
            $"SELECT COUNT(*) FROM [{_AuditSchema}].[AuditLogEntries];",
            connection
        );

        return (int)(await command.ExecuteScalarAsync(AbortToken))!;
    }

    private async Task _ExecuteAsync(string sql)
    {
        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync(AbortToken);
        await using var command = new SqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync(AbortToken);
    }
}

public sealed class SqlServerMetricsAuditedNote
{
    public Guid Id { get; set; }

    public string Title { get; set; } = "";
}

public sealed class SqlServerMetricsAuditDbContext(DbContextOptions<SqlServerMetricsAuditDbContext> options)
    : HeadlessDbContext(options)
{
    public const string Schema = "audit_log_mssql_metrics_app";

    public DbSet<SqlServerMetricsAuditedNote> Notes => Set<SqlServerMetricsAuditedNote>();

    public override string DefaultSchema => Schema;

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);
        modelBuilder.Entity<SqlServerMetricsAuditedNote>(b =>
        {
            b.ToTable("Notes");
            b.IsAudited();
            b.Property(e => e.Id).ValueGeneratedNever();
        });
    }
}
