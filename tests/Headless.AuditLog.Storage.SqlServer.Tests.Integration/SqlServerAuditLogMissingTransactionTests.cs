// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Transactions;
using Headless.AuditLog;
using Headless.EntityFramework;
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
/// Drives <see cref="AuditLogOptions.MissingTransactionStrategy"/> through a real <see cref="HeadlessDbContext"/> save
/// and <see cref="IAuditLog{TContext}"/> on the same SQL Server database.
/// </summary>
[Collection<SqlServerAuditLogFixture>]
public sealed class SqlServerAuditLogMissingTransactionTests(SqlServerAuditLogFixture fixture) : TestBase
{
    private const string _AuditSchema = "audit_log_mssql_strict";
    private const string _AppSchema = "audit_log_mssql_strict_app";

    [Fact]
    public async Task should_commit_entity_and_audit_row_together_and_leave_no_audit_row_when_save_fails()
    {
        // given — the save pipeline begins its own transaction for an audited save, so the store joins it
        using var host = await _StartHostAsync(MissingTransactionStrategy.Throw);
        var id = Guid.NewGuid();

        await using (var scope = host.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<SqlServerStrictAuditDbContext>();
            db.Notes.Add(new SqlServerAuditedNote { Id = id, Title = "first" });
            await db.SaveChangesAsync(AbortToken);
        }

        (await _CountNotesAsync(host, id)).Should().Be(1);
        (await _CountAuditRowsAsync("EntityId", id.ToString())).Should().Be(1);

        // when — a duplicate insert fails after the audit row is written
        await using (var scope = host.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<SqlServerStrictAuditDbContext>();
            db.Notes.Add(new SqlServerAuditedNote { Id = id, Title = "duplicate" });
            var act = () => db.SaveChangesAsync(AbortToken);

            await act.Should().ThrowAsync<DbUpdateException>();
        }

        // then — only the first save's entity and audit row exist
        (await _CountNotesAsync(host, id)).Should().Be(1);
        (await _CountAuditRowsAsync("EntityId", id.ToString())).Should().Be(1);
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
            var db = scope.ServiceProvider.GetRequiredService<SqlServerStrictAuditDbContext>();
            await using var transaction = await db.Database.BeginTransactionAsync(AbortToken);
            db.Notes.Add(new SqlServerAuditedNote { Id = id, Title = "rolled back" });
            await db.SaveChangesAsync(AbortToken);
            await transaction.RollbackAsync(AbortToken);
        }

        // then
        (await _CountNotesAsync(host, id)).Should().Be(0);
        (await _CountAuditRowsAsync("EntityId", id.ToString())).Should().Be(0);
    }

    [Fact]
    public async Task should_throw_and_write_nothing_when_strict_log_runs_outside_a_transaction()
    {
        // given
        using var host = await _StartHostAsync(MissingTransactionStrategy.Throw);
        await using var scope = host.Services.CreateAsyncScope();
        var auditLog = scope.ServiceProvider.GetRequiredService<IAuditLog<SqlServerStrictAuditDbContext>>();

        // when
        var act = () => auditLog.LogAsync(new AuditLogWriteRequest { Action = "strict.log_outside" }, AbortToken);

        // then
        await act.Should()
            .ThrowAsync<InvalidOperationException>()
            .WithMessage($"*{typeof(SqlServerStrictAuditDbContext).FullName}*has no active transaction*");
        (await _CountAuditRowsAsync("Action", "strict.log_outside")).Should().Be(0);
    }

    [Theory]
    [InlineData(MissingTransactionStrategy.Throw, true, 1)]
    [InlineData(MissingTransactionStrategy.Throw, false, 0)]
    [InlineData(MissingTransactionStrategy.Continue, false, 0)]
    public async Task should_enlist_log_with_the_caller_transaction(
        MissingTransactionStrategy strategy,
        bool commit,
        int expectedRows
    )
    {
        // given
        using var host = await _StartHostAsync(strategy);
        var action = $"strict.log_{strategy}_{commit}";
        await using var scope = host.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<SqlServerStrictAuditDbContext>();
        var auditLog = scope.ServiceProvider.GetRequiredService<IAuditLog<SqlServerStrictAuditDbContext>>();
        await using var transaction = await db.Database.BeginTransactionAsync(AbortToken);

        // when — under locking READ COMMITTED a second connection blocks on uncommitted inserts, so the rollback cases prove enlistment
        await auditLog.LogAsync(new AuditLogWriteRequest { Action = action }, AbortToken);

        if (commit)
        {
            await transaction.CommitAsync(AbortToken);
        }
        else
        {
            await transaction.RollbackAsync(AbortToken);
        }

        // then
        (await _CountAuditRowsAsync("Action", action)).Should().Be(expectedRows);
    }

    [Theory]
    [InlineData(MissingTransactionStrategy.Throw, true, 1)]
    [InlineData(MissingTransactionStrategy.Throw, false, 0)]
    [InlineData(MissingTransactionStrategy.Continue, false, 0)]
    public async Task should_write_log_in_the_unit_the_caller_passes(
        MissingTransactionStrategy strategy,
        bool commit,
        int expectedRows
    )
    {
        // given - the unit runs on a connection the scope's context knows nothing about
        using var host = await _StartHostAsync(strategy);
        var action = $"unit.log_{strategy}_{commit}";
        await using var scope = host.Services.CreateAsyncScope();
        var auditLog = scope.ServiceProvider.GetRequiredService<IAuditLog<SqlServerStrictAuditDbContext>>();
        var factory = scope.ServiceProvider.GetRequiredService<IUnitOfWorkFactory>();
        await using var connection = new SqlConnection(fixture.ConnectionString);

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
        (await _CountAuditRowsAsync("Action", action)).Should().Be(expectedRows);
    }

    [Fact]
    public async Task should_end_replay_of_a_unit_whose_transaction_someone_else_commits()
    {
        // given
        using var host = await _StartHostAsync(MissingTransactionStrategy.Throw);
        await using var scope = host.Services.CreateAsyncScope();
        var auditLog = scope.ServiceProvider.GetRequiredService<IAuditLog<SqlServerStrictAuditDbContext>>();
        var factory = scope.ServiceProvider.GetRequiredService<IUnitOfWorkFactory>();
        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync(AbortToken);
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(AbortToken);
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
        var auditLog = scope.ServiceProvider.GetRequiredService<IAuditLog<SqlServerStrictAuditDbContext>>();
        var factory = scope.ServiceProvider.GetRequiredService<IUnitOfWorkFactory>();
        await using var connection = new SqlConnection(
            new SqlConnectionStringBuilder(fixture.ConnectionString) { InitialCatalog = "master" }.ConnectionString
        );

        await connection.OpenAsync(AbortToken);
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(AbortToken);
        await using var unit = factory.Enlist(connection, transaction);

        // when
        var act = async () =>
            await auditLog.LogAsync(unit, new AuditLogWriteRequest { Action = "unit.other_database" }, AbortToken);

        // then
        await act.Should()
            .ThrowAsync<InvalidOperationException>()
            .WithMessage("*the relational audit log storage is configured for database*");
        unit.IsRetryPrevented.Should().BeFalse();
        (await _CountAuditRowsAsync("Action", "unit.other_database")).Should().Be(0);
    }

    [Fact]
    public async Task should_commit_log_on_its_own_connection_when_strategy_is_continue_and_no_transaction()
    {
        // given
        using var host = await _StartHostAsync(MissingTransactionStrategy.Continue);
        await using var scope = host.Services.CreateAsyncScope();
        var auditLog = scope.ServiceProvider.GetRequiredService<IAuditLog<SqlServerStrictAuditDbContext>>();

        // when
        await auditLog.LogAsync(new AuditLogWriteRequest { Action = "lenient.log_outside" }, AbortToken);

        // then
        (await _CountAuditRowsAsync("Action", "lenient.log_outside")).Should().Be(1);
    }

    [Fact]
    public async Task should_commit_writer_entry_on_its_own_connection_whatever_the_strict_strategy()
    {
        // given — the caller holds a transaction it rolls back; the standalone writer ignores it
        using var host = await _StartHostAsync(MissingTransactionStrategy.Throw);
        await using var scope = host.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<SqlServerStrictAuditDbContext>();
        var writer = scope.ServiceProvider.GetRequiredService<IAuditLogWriter<SqlServerStrictAuditDbContext>>();
        await using var transaction = await db.Database.BeginTransactionAsync(AbortToken);

        // when
        await writer.WriteAsync(new AuditLogWriteRequest { Action = "strict.writer" }, AbortToken);
        await transaction.RollbackAsync(AbortToken);

        // then
        (await _CountAuditRowsAsync("Action", "strict.writer")).Should().Be(1);
    }

    [Fact]
    public async Task should_keep_every_own_connection_write_when_a_callers_transaction_scope_rolls_back()
    {
        // given
        using var host = await _StartHostAsync(MissingTransactionStrategy.Continue);
        await using var scope = host.Services.CreateAsyncScope();
        var reader = scope.ServiceProvider.GetRequiredService<IReadAuditLog<SqlServerStrictAuditDbContext>>();
        var auditLog = scope.ServiceProvider.GetRequiredService<IAuditLog<SqlServerStrictAuditDbContext>>();
        var writer = scope.ServiceProvider.GetRequiredService<IAuditLogWriter<SqlServerStrictAuditDbContext>>();

        // when — the read comes first, because one that joined the scope would hold locks the writes then wait for
        using (new TransactionScope(TransactionScopeAsyncFlowOption.Enabled))
        {
            var before = await reader.QueryAsync(new AuditLogQuery { Action = "scope.writer" }, AbortToken);
            before.Items.Should().BeEmpty();
            await writer.WriteAsync(new AuditLogWriteRequest { Action = "scope.writer" }, AbortToken);
            await auditLog.LogAsync(new AuditLogWriteRequest { Action = "scope.log" }, AbortToken);
        }

        // then
        (await _CountAuditRowsAsync("Action", "scope.writer")).Should().Be(1);
        (await _CountAuditRowsAsync("Action", "scope.log")).Should().Be(1);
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
        var db = scope.ServiceProvider.GetRequiredService<SqlServerStrictAuditDbContext>();
        var auditLog = scope.ServiceProvider.GetRequiredService<IAuditLog<SqlServerStrictAuditDbContext>>();
        var writer = scope.ServiceProvider.GetRequiredService<IAuditLogWriter<SqlServerStrictAuditDbContext>>();
        await using var transaction = await db.Database.BeginTransactionAsync(AbortToken);

        // when
        await auditLog.LogAsync(new AuditLogWriteRequest { Action = "client.log" }, AbortToken);
        await transaction.CommitAsync(AbortToken);
        await writer.WriteAsync(new AuditLogWriteRequest { Action = "client.writer" }, AbortToken);

        // then
        (
            await SqlServerTestDatabase.ScalarAsync<int>(
                fixture.ConnectionString,
                $"SELECT COUNT(*) FROM [{_AuditSchema}].[AuditLogEntries] WHERE [IpAddress] = @value AND [UserAgent] = 'agent/1.0';",
                [("@value", "198.51.100.23")],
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
        await SqlServerTestDatabase.ExecuteAsync(
            fixture.ConnectionString,
            $"""
            DROP TABLE IF EXISTS [{_AuditSchema}].[AuditLogEntries];
            DROP TABLE IF EXISTS [{_AuditSchema}].[headless_schema_history];
            DROP SCHEMA IF EXISTS [{_AuditSchema}];
            DROP TABLE IF EXISTS [{_AppSchema}].[Notes];
            DROP SCHEMA IF EXISTS [{_AppSchema}];
            """,
            AbortToken
        );

        var host = await SqlServerTestDatabase.StartHostAsync(
            fixture.ConnectionString,
            _AuditSchema,
            configureOptions: options => options.MissingTransactionStrategy = strategy,
            configureBuilder: builder =>
            {
                builder.Services.AddHeadlessDbContext<SqlServerStrictAuditDbContext>(options =>
                    options.UseSqlServer(fixture.ConnectionString)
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
            var db = scope.ServiceProvider.GetRequiredService<SqlServerStrictAuditDbContext>();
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
        var db = scope.ServiceProvider.GetRequiredService<SqlServerStrictAuditDbContext>();

        return await db.Notes.CountAsync(note => note.Id == id, AbortToken);
    }

    private Task<int> _CountAuditRowsAsync(string column, string value)
    {
        return SqlServerTestDatabase.CountRowsAsync(fixture.ConnectionString, _AuditSchema, column, value, AbortToken);
    }
}

public sealed class SqlServerAuditedNote
{
    public Guid Id { get; set; }

    public string Title { get; set; } = "";
}

public sealed class SqlServerStrictAuditDbContext(DbContextOptions<SqlServerStrictAuditDbContext> options)
    : HeadlessDbContext(options)
{
    public DbSet<SqlServerAuditedNote> Notes => Set<SqlServerAuditedNote>();

    public override string DefaultSchema => "audit_log_mssql_strict_app";

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);
        modelBuilder.Entity<SqlServerAuditedNote>(b =>
        {
            b.ToTable("Notes");
            b.IsAudited();
            b.Property(e => e.Id).ValueGeneratedNever();
        });
    }
}
