// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Transactions;
using Headless.AuditLog;
using Headless.EntityFramework;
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
/// Drives <see cref="AuditLogOptions.MissingTransactionStrategy"/> through a real <see cref="HeadlessDbContext"/> save
/// and <see cref="IAuditLog{TContext}"/> on the same PostgreSQL database.
/// </summary>
[Collection<PostgreSqlAuditLogFixture>]
public sealed class PostgreSqlAuditLogMissingTransactionTests(PostgreSqlAuditLogFixture fixture) : TestBase
{
    private const string _AuditSchema = "audit_log_pg_strict";
    private const string _AppSchema = "audit_log_pg_strict_app";

    [Fact]
    public async Task should_commit_entity_and_audit_row_together_and_leave_no_audit_row_when_save_fails()
    {
        // given — the save pipeline begins its own transaction for an audited save, so the store joins it
        using var host = await _StartHostAsync(MissingTransactionStrategy.Throw);
        var id = Guid.NewGuid();

        await using (var scope = host.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<StrictAuditDbContext>();
            db.Notes.Add(new AuditedNote { Id = id, Title = "first" });
            await db.SaveChangesAsync(AbortToken);
        }

        (await _CountNotesAsync(host, id)).Should().Be(1);
        (await _CountAuditRowsAsync("entity_id", id.ToString())).Should().Be(1);

        // when — a duplicate insert fails after the audit row is written
        await using (var scope = host.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<StrictAuditDbContext>();
            db.Notes.Add(new AuditedNote { Id = id, Title = "duplicate" });
            var act = () => db.SaveChangesAsync(AbortToken);

            await act.Should().ThrowAsync<DbUpdateException>();
        }

        // then — only the first save's entity and audit row exist
        (await _CountNotesAsync(host, id)).Should().Be(1);
        (await _CountAuditRowsAsync("entity_id", id.ToString())).Should().Be(1);
    }

    [Fact]
    public async Task should_remove_entity_and_audit_row_when_the_caller_rolls_back_a_strict_save()
    {
        // given
        using var host = await _StartHostAsync(MissingTransactionStrategy.Throw);
        var id = Guid.NewGuid();

        // when
        await using (var scope = host.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<StrictAuditDbContext>();
            await using var transaction = await db.Database.BeginTransactionAsync(AbortToken);
            db.Notes.Add(new AuditedNote { Id = id, Title = "rolled back" });
            await db.SaveChangesAsync(AbortToken);
            await transaction.RollbackAsync(AbortToken);
        }

        // then
        (await _CountNotesAsync(host, id)).Should().Be(0);
        (await _CountAuditRowsAsync("entity_id", id.ToString())).Should().Be(0);
    }

    [Fact]
    public async Task should_throw_and_write_nothing_when_strict_log_runs_outside_a_transaction()
    {
        // given
        using var host = await _StartHostAsync(MissingTransactionStrategy.Throw);
        await using var scope = host.Services.CreateAsyncScope();
        var auditLog = scope.ServiceProvider.GetRequiredService<IAuditLog<StrictAuditDbContext>>();

        // when
        var act = () => auditLog.LogAsync(new AuditLogWriteRequest { Action = "strict.log_outside" }, AbortToken);

        // then
        await act.Should()
            .ThrowAsync<InvalidOperationException>()
            .WithMessage($"*{typeof(StrictAuditDbContext).FullName}*has no active transaction*");
        (await _CountAuditRowsAsync("action", "strict.log_outside")).Should().Be(0);
    }

    [Theory]
    [InlineData(MissingTransactionStrategy.Throw, true, 1)]
    [InlineData(MissingTransactionStrategy.Throw, false, 0)]
    [InlineData(MissingTransactionStrategy.Continue, false, 0)]
    public async Task should_enlist_log_with_the_caller_transaction(
        MissingTransactionStrategy strategy,
        bool commit,
        long expectedRows
    )
    {
        // given
        using var host = await _StartHostAsync(strategy);
        var action = $"strict.log_{strategy}_{commit}";
        await using var scope = host.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<StrictAuditDbContext>();
        var auditLog = scope.ServiceProvider.GetRequiredService<IAuditLog<StrictAuditDbContext>>();
        await using var transaction = await db.Database.BeginTransactionAsync(AbortToken);

        // when
        await auditLog.LogAsync(new AuditLogWriteRequest { Action = action }, AbortToken);
        var visibleBeforeEnd = await _CountAuditRowsAsync("action", action);

        if (commit)
        {
            await transaction.CommitAsync(AbortToken);
        }
        else
        {
            await transaction.RollbackAsync(AbortToken);
        }

        // then
        visibleBeforeEnd.Should().Be(0);
        (await _CountAuditRowsAsync("action", action)).Should().Be(expectedRows);
    }

    [Theory]
    [InlineData(MissingTransactionStrategy.Throw, true, 1)]
    [InlineData(MissingTransactionStrategy.Throw, false, 0)]
    [InlineData(MissingTransactionStrategy.Continue, false, 0)]
    public async Task should_write_log_in_the_unit_the_caller_passes(
        MissingTransactionStrategy strategy,
        bool commit,
        long expectedRows
    )
    {
        // given - the unit runs on a connection the scope's context knows nothing about
        using var host = await _StartHostAsync(strategy);
        var action = $"unit.log_{strategy}_{commit}";
        await using var scope = host.Services.CreateAsyncScope();
        var auditLog = scope.ServiceProvider.GetRequiredService<IAuditLog<StrictAuditDbContext>>();
        var factory = scope.ServiceProvider.GetRequiredService<IUnitOfWorkFactory>();
        await using var connection = new NpgsqlConnection(fixture.ConnectionString);

        // when
        await factory.RunAsync(
            connection,
            async (unit, ct) =>
            {
                await auditLog.LogAsync(unit, new AuditLogWriteRequest { Action = action }, ct);

                if (!commit)
                {
                    await unit.RollbackAsync();
                }
            },
            AbortToken
        );

        // then
        (await _CountAuditRowsAsync("action", action)).Should().Be(expectedRows);
    }

    [Fact]
    public async Task should_end_replay_of_a_unit_whose_transaction_someone_else_commits()
    {
        // given
        using var host = await _StartHostAsync(MissingTransactionStrategy.Throw);
        await using var scope = host.Services.CreateAsyncScope();
        var auditLog = scope.ServiceProvider.GetRequiredService<IAuditLog<StrictAuditDbContext>>();
        var factory = scope.ServiceProvider.GetRequiredService<IUnitOfWorkFactory>();
        await using var connection = new NpgsqlConnection(fixture.ConnectionString);
        await connection.OpenAsync(AbortToken);
        await using var transaction = await connection.BeginTransactionAsync(AbortToken);
        await using var unit = factory.Enlist(connection, transaction);

        // when
        await auditLog.LogAsync(unit, new AuditLogWriteRequest { Action = "unit.observed" }, AbortToken);

        // then
        unit.IsRetryPrevented.Should().BeTrue();
    }

    [Fact]
    public async Task should_refuse_log_in_a_unit_on_another_database()
    {
        // given
        using var host = await _StartHostAsync(MissingTransactionStrategy.Continue);
        await using var scope = host.Services.CreateAsyncScope();
        var auditLog = scope.ServiceProvider.GetRequiredService<IAuditLog<StrictAuditDbContext>>();
        var factory = scope.ServiceProvider.GetRequiredService<IUnitOfWorkFactory>();
        await using var connection = new NpgsqlConnection(
            new NpgsqlConnectionStringBuilder(fixture.ConnectionString) { Database = "postgres" }.ConnectionString
        );

        await connection.OpenAsync(AbortToken);
        await using var transaction = await connection.BeginTransactionAsync(AbortToken);
        await using var unit = factory.Enlist(connection, transaction);

        // when
        var act = async () =>
            await auditLog.LogAsync(unit, new AuditLogWriteRequest { Action = "unit.other_database" }, AbortToken);

        // then
        await act.Should()
            .ThrowAsync<InvalidOperationException>()
            .WithMessage("*the relational audit log storage is configured for database*");
        unit.IsRetryPrevented.Should().BeFalse();
        (await _CountAuditRowsAsync("action", "unit.other_database")).Should().Be(0);
    }

    [Fact]
    public async Task should_commit_log_on_its_own_connection_when_strategy_is_continue_and_no_transaction()
    {
        // given
        using var host = await _StartHostAsync(MissingTransactionStrategy.Continue);
        await using var scope = host.Services.CreateAsyncScope();
        var auditLog = scope.ServiceProvider.GetRequiredService<IAuditLog<StrictAuditDbContext>>();

        // when
        await auditLog.LogAsync(new AuditLogWriteRequest { Action = "lenient.log_outside" }, AbortToken);

        // then
        (await _CountAuditRowsAsync("action", "lenient.log_outside")).Should().Be(1);
    }

    [Fact]
    public async Task should_commit_writer_entry_on_its_own_connection_whatever_the_strict_strategy()
    {
        // given — the caller holds a transaction it rolls back; the standalone writer ignores it
        using var host = await _StartHostAsync(MissingTransactionStrategy.Throw);
        await using var scope = host.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<StrictAuditDbContext>();
        var writer = scope.ServiceProvider.GetRequiredService<IAuditLogWriter<StrictAuditDbContext>>();
        await using var transaction = await db.Database.BeginTransactionAsync(AbortToken);

        // when
        await writer.WriteAsync(new AuditLogWriteRequest { Action = "strict.writer" }, AbortToken);
        await transaction.RollbackAsync(AbortToken);

        // then
        (await _CountAuditRowsAsync("action", "strict.writer")).Should().Be(1);
    }

    [Fact]
    public async Task should_keep_every_own_connection_write_when_a_callers_transaction_scope_rolls_back()
    {
        // given
        using var host = await _StartHostAsync(MissingTransactionStrategy.Continue);
        await using var scope = host.Services.CreateAsyncScope();
        var reader = scope.ServiceProvider.GetRequiredService<IReadAuditLog<StrictAuditDbContext>>();
        var auditLog = scope.ServiceProvider.GetRequiredService<IAuditLog<StrictAuditDbContext>>();
        var writer = scope.ServiceProvider.GetRequiredService<IAuditLogWriter<StrictAuditDbContext>>();

        // when — the read comes first, because one that joined the scope would hold locks the writes then wait for
        using (new TransactionScope(TransactionScopeAsyncFlowOption.Enabled))
        {
            var before = await reader.QueryAsync(new AuditLogQuery { Action = "scope.writer" }, AbortToken);
            before.Items.Should().BeEmpty();
            await writer.WriteAsync(new AuditLogWriteRequest { Action = "scope.writer" }, AbortToken);
            await auditLog.LogAsync(new AuditLogWriteRequest { Action = "scope.log" }, AbortToken);
        }

        // then
        (await _CountAuditRowsAsync("action", "scope.writer")).Should().Be(1);
        (await _CountAuditRowsAsync("action", "scope.log")).Should().Be(1);
    }

    [Fact]
    public async Task should_let_a_callers_transaction_scope_commit_when_the_log_is_read_inside_it()
    {
        // given
        using var host = await _StartHostAsync(MissingTransactionStrategy.Continue);
        await using var services = host.Services.CreateAsyncScope();
        var db = services.ServiceProvider.GetRequiredService<StrictAuditDbContext>();
        var reader = services.ServiceProvider.GetRequiredService<IReadAuditLog<StrictAuditDbContext>>();

        // when — a read that joined beside the caller's own connection would make the commit a distributed one, and
        // PostgreSQL refuses it only then
        var act = async () =>
        {
            using var scope = new TransactionScope(TransactionScopeAsyncFlowOption.Enabled);
            await db.Database.OpenConnectionAsync(AbortToken);
            await reader.QueryAsync(new AuditLogQuery { Action = "scope.read" }, AbortToken);
            scope.Complete();
        };

        // then
        await act.Should().NotThrowAsync();
    }

    [Fact]
    public async Task should_record_registered_client_info_on_log_and_writer_entries()
    {
        // given
        var clientInfo = Substitute.For<IAuditClientInfoProvider>();
        clientInfo.IpAddress.Returns("198.51.100.23");
        clientInfo.UserAgent.Returns("agent/1.0");
        using var host = await _StartHostAsync(MissingTransactionStrategy.Throw, clientInfo);
        await using var scope = host.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<StrictAuditDbContext>();
        var auditLog = scope.ServiceProvider.GetRequiredService<IAuditLog<StrictAuditDbContext>>();
        var writer = scope.ServiceProvider.GetRequiredService<IAuditLogWriter<StrictAuditDbContext>>();
        await using var transaction = await db.Database.BeginTransactionAsync(AbortToken);

        // when
        await auditLog.LogAsync(new AuditLogWriteRequest { Action = "client.log" }, AbortToken);
        await transaction.CommitAsync(AbortToken);
        await writer.WriteAsync(new AuditLogWriteRequest { Action = "client.writer" }, AbortToken);

        // then
        (
            await PostgreSqlTestDatabase.ScalarAsync<long>(
                fixture.ConnectionString,
                $"""SELECT COUNT(*) FROM "{_AuditSchema}"."audit_log_entries" WHERE "ip_address" = @value AND "user_agent" = 'agent/1.0';""",
                [("value", "198.51.100.23")],
                AbortToken
            )
        )
            .Should()
            .Be(2);
    }

    private async Task<IHost> _StartHostAsync(
        MissingTransactionStrategy strategy,
        IAuditClientInfoProvider? clientInfo = null
    )
    {
        await PostgreSqlTestDatabase.ExecuteAsync(
            fixture.ConnectionString,
            $"""DROP SCHEMA IF EXISTS "{_AuditSchema}" CASCADE; DROP SCHEMA IF EXISTS "{_AppSchema}" CASCADE;""",
            AbortToken
        );

        var host = await PostgreSqlTestDatabase.StartHostAsync(
            fixture.ConnectionString,
            _AuditSchema,
            configureOptions: options => options.MissingTransactionStrategy = strategy,
            configureBuilder: builder =>
            {
                builder.Services.AddHeadlessDbContext<StrictAuditDbContext>(options =>
                    options.UseNpgsql(fixture.ConnectionString)
                );

                if (clientInfo is not null)
                {
                    builder.Services.AddSingleton(clientInfo);
                }
            },
            dropSchema: false,
            cancellationToken: AbortToken
        );

        try
        {
            await using var scope = host.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<StrictAuditDbContext>();
            await db.GetService<IRelationalDatabaseCreator>().CreateTablesAsync(AbortToken);
            return host;
        }
        catch
        {
            host.Dispose();
            throw;
        }
    }

    private static async Task<int> _CountNotesAsync(IHost host, Guid id)
    {
        await using var scope = host.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<StrictAuditDbContext>();

        return await db.Notes.CountAsync(note => note.Id == id, AbortToken);
    }

    private Task<long> _CountAuditRowsAsync(string column, string value)
    {
        return PostgreSqlTestDatabase.CountRowsAsync(fixture.ConnectionString, _AuditSchema, column, value, AbortToken);
    }
}

public sealed class AuditedNote
{
    public Guid Id { get; set; }

    public string Title { get; set; } = "";
}

public sealed class StrictAuditDbContext(DbContextOptions<StrictAuditDbContext> options) : HeadlessDbContext(options)
{
    public DbSet<AuditedNote> Notes => Set<AuditedNote>();

    public override string DefaultSchema => "audit_log_pg_strict_app";

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);
        modelBuilder.Entity<AuditedNote>(b =>
        {
            b.ToTable("Notes");
            b.IsAudited();
            b.Property(e => e.Id).ValueGeneratedNever();
        });
    }
}
