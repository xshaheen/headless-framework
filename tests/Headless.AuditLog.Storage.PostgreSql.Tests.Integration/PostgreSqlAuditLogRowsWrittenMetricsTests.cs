// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Diagnostics.Metrics;
using Headless.AuditLog;
using Headless.EntityFramework;
using Headless.Hosting;
using Headless.Testing;
using Headless.Testing.Tests;
using Headless.UnitOfWork;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;

namespace Tests;

/// <summary>
/// Drives the rows-written counter of raw PostgreSQL storage through a real <see cref="HeadlessDbContext"/> and the
/// units of work begun on it.
/// </summary>
[Collection<PostgreSqlAuditLogFixture>]
public sealed class PostgreSqlAuditLogRowsWrittenMetricsTests(PostgreSqlAuditLogFixture fixture) : TestBase
{
    private const string _AuditSchema = "audit_log_pg_metrics";
    private const string _RowsWritten = "headless.audit_log.rows.written";
    private const string _StorageTag = "headless.audit_log.storage";
    private const string _Storage = "postgresql";

    [Fact]
    public async Task should_count_two_explicit_events_when_their_unit_commits()
    {
        // given
        using var host = await _StartHostAsync();
        using var capture = TelemetryRecorder.ForMeterFactory(
            host.Services.GetRequiredService<IMeterFactory>(),
            AuditLogDiagnostics.MeterName
        );
        await using var scope = host.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<MetricsAuditDbContext>();
        var auditLog = scope.ServiceProvider.GetRequiredService<IAuditLog<MetricsAuditDbContext>>();
        var factory = scope.ServiceProvider.GetRequiredService<IUnitOfWorkFactory>();
        double countedBeforeCommit = -1;

        // when
        await factory.RunAsync(
            db,
            async (_, ct) =>
            {
                await auditLog.LogAsync(new AuditLogWriteRequest { Action = "metrics.first" }, ct);
                await auditLog.LogAsync(new AuditLogWriteRequest { Action = "metrics.second" }, ct);
                countedBeforeCommit = _RowsCounted(capture);
            },
            AbortToken
        );

        // then
        countedBeforeCommit.Should().Be(0);
        _RowsCounted(capture).Should().Be(2);
        capture.Of(_RowsWritten).Should().OnlyContain(m => Equals(m.Tags.GetValueOrDefault(_StorageTag), _Storage));
        (await _CountAuditRowsAsync()).Should().Be(2);
    }

    [Fact]
    public async Task should_count_nothing_when_the_unit_rolls_back()
    {
        // given
        using var host = await _StartHostAsync();
        using var capture = TelemetryRecorder.ForMeterFactory(
            host.Services.GetRequiredService<IMeterFactory>(),
            AuditLogDiagnostics.MeterName
        );
        await using var scope = host.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<MetricsAuditDbContext>();
        var auditLog = scope.ServiceProvider.GetRequiredService<IAuditLog<MetricsAuditDbContext>>();
        var factory = scope.ServiceProvider.GetRequiredService<IUnitOfWorkFactory>();

        // when
        await factory.RunAsync(
            db,
            async (unit, _) =>
            {
                await auditLog.LogAsync(new AuditLogWriteRequest { Action = "metrics.first" }, AbortToken);
                db.Notes.Add(new MetricsAuditedNote { Id = Guid.NewGuid(), Title = "rolled back" });
                await db.SaveChangesAsync(AbortToken);
                await unit.RollbackAsync();
            },
            AbortToken
        );

        // then
        _RowsCounted(capture).Should().Be(0);
        (await _CountAuditRowsAsync()).Should().Be(0);
    }

    [Fact]
    public async Task should_count_a_captured_row_when_the_save_commits()
    {
        // given
        using var host = await _StartHostAsync();
        using var capture = TelemetryRecorder.ForMeterFactory(
            host.Services.GetRequiredService<IMeterFactory>(),
            AuditLogDiagnostics.MeterName
        );
        await using var scope = host.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<MetricsAuditDbContext>();

        // when
        db.Notes.Add(new MetricsAuditedNote { Id = Guid.NewGuid(), Title = "saved" });
        await db.SaveChangesAsync(AbortToken);

        // then
        _RowsCounted(capture).Should().Be(1);
        capture.Of(_RowsWritten).Should().OnlyContain(m => Equals(m.Tags.GetValueOrDefault(_StorageTag), _Storage));
    }

    [Fact]
    public async Task should_count_a_captured_row_when_a_synchronous_save_commits()
    {
        // given
        using var host = await _StartHostAsync();
        using var capture = TelemetryRecorder.ForMeterFactory(
            host.Services.GetRequiredService<IMeterFactory>(),
            AuditLogDiagnostics.MeterName
        );
        await using var scope = host.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<MetricsAuditDbContext>();

        // when
        db.Notes.Add(new MetricsAuditedNote { Id = Guid.NewGuid(), Title = "saved" });
        db.SaveChanges();

        // then
        _RowsCounted(capture).Should().Be(1);
    }

    [Fact]
    public async Task should_count_a_row_written_in_a_passed_unit_no_connection_is_bound_to()
    {
        // given - a unit over a custom resource, which the row's connection cannot lead back to
        using var host = await _StartHostAsync();
        using var capture = TelemetryRecorder.ForMeterFactory(
            host.Services.GetRequiredService<IMeterFactory>(),
            AuditLogDiagnostics.MeterName
        );
        await using var scope = host.Services.CreateAsyncScope();
        var auditLog = scope.ServiceProvider.GetRequiredService<IAuditLog<MetricsAuditDbContext>>();
        await using var connection = new NpgsqlConnection(fixture.ConnectionString);
        await connection.OpenAsync(AbortToken);
        await using var transaction = await connection.BeginTransactionAsync(AbortToken);
        var resource = Substitute.For<IRelationalUnitOfWorkResource>();
        resource.Connection.Returns(connection);
        resource.Transaction.Returns(transaction);
        await using var unit = scope.ServiceProvider.GetRequiredService<IUnitOfWorkFactory>().Enlist(resource);

        // when
        await auditLog.LogAsync(unit, new AuditLogWriteRequest { Action = "metrics.passed_unit" }, AbortToken);
        var countedBeforeCommit = _RowsCounted(capture);
        await transaction.CommitAsync(AbortToken);
        await unit.CompleteAsync(AbortToken);

        // then
        countedBeforeCommit.Should().Be(0);
        _RowsCounted(capture).Should().Be(1);
        (await _CountAuditRowsAsync()).Should().Be(1);
    }

    [Fact]
    public async Task should_not_count_rows_committed_by_a_transaction_begun_outside_a_unit()
    {
        // given
        using var host = await _StartHostAsync();
        using var capture = TelemetryRecorder.ForMeterFactory(
            host.Services.GetRequiredService<IMeterFactory>(),
            AuditLogDiagnostics.MeterName
        );
        await using var scope = host.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<MetricsAuditDbContext>();
        var auditLog = scope.ServiceProvider.GetRequiredService<IAuditLog<MetricsAuditDbContext>>();

        // when
        await using (var transaction = await db.Database.BeginTransactionAsync(AbortToken))
        {
            await auditLog.LogAsync(new AuditLogWriteRequest { Action = "metrics.outside_unit" }, AbortToken);
            await transaction.CommitAsync(AbortToken);
        }

        // then
        (await _CountAuditRowsAsync()).Should().Be(1);
        _RowsCounted(capture).Should().Be(0);
    }

    [Fact]
    public async Task should_count_a_standalone_write_once_it_commits()
    {
        // given
        using var host = await _StartHostAsync();
        using var capture = TelemetryRecorder.ForMeterFactory(
            host.Services.GetRequiredService<IMeterFactory>(),
            AuditLogDiagnostics.MeterName
        );
        var writer = host.Services.GetRequiredService<IAuditLogWriter<MetricsAuditDbContext>>();

        // when
        await writer.WriteAsync(new AuditLogWriteRequest { Action = "metrics.standalone" }, AbortToken);

        // then
        _RowsCounted(capture).Should().Be(1);
        capture.Of(_RowsWritten).Should().OnlyContain(m => Equals(m.Tags.GetValueOrDefault(_StorageTag), _Storage));
    }

    private static double _RowsCounted(TelemetryRecorder capture) => capture.Of(_RowsWritten).Sum(static m => m.Value);

    private async Task<IHost> _StartHostAsync()
    {
        await _ExecuteAsync(
            $"""DROP SCHEMA IF EXISTS "{_AuditSchema}" CASCADE; DROP SCHEMA IF EXISTS "{MetricsAuditDbContext.Schema}" CASCADE;"""
        );

        var builder = Host.CreateApplicationBuilder(
            new HostApplicationBuilderSettings { EnvironmentName = Headless.EnvironmentNames.Test }
        );
        builder.Services.AddHeadlessDbContext<MetricsAuditDbContext>(options =>
            options.UseNpgsql(fixture.ConnectionString)
        );
        builder.Services.AddHeadlessAuditLog(setup =>
        {
            setup.ConfigureStorage(options => options.Schema = _AuditSchema);
            setup.UsePostgreSql(fixture.ConnectionString);
        });
        builder.Services.AddDeployStepsOnStartup(o => o.Seed = false);
        var host = builder.Build();
        await host.StartAsync(AbortToken);

        await using var scope = host.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<MetricsAuditDbContext>();
        await db.GetService<IRelationalDatabaseCreator>().CreateTablesAsync(AbortToken);

        return host;
    }

    private async Task<long> _CountAuditRowsAsync()
    {
        // A fresh connection sees only committed rows.
        await using var connection = new NpgsqlConnection(fixture.ConnectionString);
        await connection.OpenAsync(AbortToken);
        await using var command = new NpgsqlCommand(
            $"""SELECT COUNT(*) FROM "{_AuditSchema}"."audit_log_entries";""",
            connection
        );

        return (long)(await command.ExecuteScalarAsync(AbortToken))!;
    }

    private async Task _ExecuteAsync(string sql)
    {
        await using var connection = new NpgsqlConnection(fixture.ConnectionString);
        await connection.OpenAsync(AbortToken);
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync(AbortToken);
    }
}

public sealed class MetricsAuditedNote
{
    public Guid Id { get; set; }

    public string Title { get; set; } = "";
}

public sealed class MetricsAuditDbContext(DbContextOptions<MetricsAuditDbContext> options) : HeadlessDbContext(options)
{
    public const string Schema = "audit_log_pg_metrics_app";

    public DbSet<MetricsAuditedNote> Notes => Set<MetricsAuditedNote>();

    public override string DefaultSchema => Schema;

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);
        modelBuilder.Entity<MetricsAuditedNote>(b =>
        {
            b.ToTable("Notes");
            b.IsAudited();
            b.Property(e => e.Id).ValueGeneratedNever();
        });
    }
}
