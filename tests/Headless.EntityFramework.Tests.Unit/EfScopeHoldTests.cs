// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data;
using System.Data.Common;
using Headless.EntityFramework.Internal;
using Headless.Testing.Tests;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Tests;

/// <summary>The hold on a provider without an upsert of its own here, which updates the row or inserts it.</summary>
public sealed class EfScopeHoldTests : TestBase
{
    private static readonly string[] _LengthOptions = ["ScopeOptions.NameLength", "ScopeOptions.KeyLength"];

    private readonly SqliteConnection _connection = new("Data Source=:memory:");
    private readonly RecordingInterceptor _commands = new();
    private readonly List<int> _statementsWhenKeysFit = [];

    public override async ValueTask InitializeAsync()
    {
        await base.InitializeAsync();
        await _connection.OpenAsync(AbortToken);
        await using var context = _CreateContext();
        await context.Database.EnsureCreatedAsync(AbortToken);
    }

    protected override async ValueTask DisposeAsyncCore()
    {
        await _connection.DisposeAsync();
        await base.DisposeAsyncCore();
    }

    [Fact]
    public async Task should_create_the_row_on_the_first_hold_and_count_the_next_ones()
    {
        // when
        await _HoldAsync(["Role", "admin"]);
        var first = await _ReadAsync();
        await _HoldAsync(["Role", "admin"]);

        // then
        first.Should().Equal(("Role", "admin", 1));
        (await _ReadAsync()).Should().Equal(("Role", "admin", 2));
    }

    [Fact]
    public async Task should_use_one_row_for_a_null_and_an_empty_key()
    {
        // when
        await _HoldAsync(["Global", null], ["Global", ""]);
        await _HoldAsync(["Global", null]);

        // then
        (await _ReadAsync()).Should().Equal(("Global", "", 2));
    }

    [Fact]
    public async Task should_hold_scopes_in_ordinal_order_whatever_order_the_caller_passes()
    {
        // when
        await _HoldAsync(["b", "1"], ["a", "2"], ["B", "9"], ["a", "10"], ["a", "2"]);

        // then
        _commands
            .Scopes.Where(x => x.Sql.StartsWith("INSERT", StringComparison.Ordinal))
            .Select(x => x.Scope)
            .Should()
            .Equal("B/9", "a/10", "a/2", "b/1");
    }

    [Fact]
    public async Task should_send_nothing_without_a_scope()
    {
        await _HoldAsync();

        _commands.Scopes.Should().BeEmpty();
    }

    [Fact]
    public async Task should_refuse_a_key_longer_than_its_column_before_the_first_statement()
    {
        // when: the scope that fits comes first in the order
        var act = () => _HoldAsync(["Role", "a"], ["Role", "b12345678"]);

        // then
        (await act.Should().ThrowAsync<ArgumentException>())
            .Which.Message.Should()
            .StartWith("A key of 9 characters does not fit its column, which holds 8. Raise `ScopeOptions.KeyLength`");
        _commands.Scopes.Should().BeEmpty();
        _statementsWhenKeysFit.Should().BeEmpty();
    }

    [Fact]
    public async Task should_tell_the_caller_once_that_every_key_fits_before_the_first_statement()
    {
        await _HoldAsync(["Role", "a"], ["Role", "b"]);

        _statementsWhenKeysFit.Should().Equal(0);
        _commands.Scopes.Should().NotBeEmpty();
    }

    [Fact]
    public async Task should_hold_a_key_that_fills_its_column_and_a_name_whose_column_type_has_no_length()
    {
        // given
        var name = new string('n', 500);

        // when
        await _HoldAsync([name, "12345678"]);

        // then
        (await _ReadAsync()).Should().Equal((name, "12345678", 1));
    }

    [Fact]
    public async Task should_hold_a_row_another_writer_created_after_the_update_found_none()
    {
        // given: the row appears between the update and the insert
        await using var context = _CreateContext();
        await using var transaction = await context.Database.BeginTransactionAsync(AbortToken);
        context.Add(new Scope { ProviderName = "Role", ProviderKey = "earlier" });
        await context.SaveChangesAsync(AbortToken);
        _commands.AfterUpdate = "INSERT INTO Scopes VALUES ('Role', 'admin', 5)";

        // when
        await EfScopeHold.TakeAsync<Scope>(
            context,
            [
                ["Role", "admin"],
            ],
            _LengthOptions,
            beforeFirstStatement: null,
            AbortToken
        );
        await transaction.CommitAsync(AbortToken);

        // then: the savepoint undid only the insert, and the caller's earlier write stays
        _commands.Scopes.Select(x => x.Sql[..6]).Should().Equal("UPDATE", "INSERT", "UPDATE");
        (await _ReadAsync()).Should().BeEquivalentTo([("Role", "earlier", 0L), ("Role", "admin", 6L)]);
    }

    [Fact]
    public async Task should_report_a_row_that_stays_invisible_as_a_concurrency_conflict()
    {
        // given: the insert meets the row, and the update still finds none, as under a snapshot older than the row
        await using var context = _CreateContext();
        await using var transaction = await context.Database.BeginTransactionAsync(AbortToken);
        _commands.InsertFault = new SqliteException("UNIQUE constraint failed", 19, 1555);

        // when
        var act = async () =>
            await EfScopeHold.TakeAsync<Scope>(
                context,
                [
                    ["Role", "admin"],
                ],
                _LengthOptions,
                beforeFirstStatement: null,
                AbortToken
            );

        // then
        await act.Should().ThrowAsync<DBConcurrencyException>();
    }

    [Fact]
    public async Task should_leave_another_insert_fault_to_the_caller()
    {
        // given
        await using var context = _CreateContext();
        await using var transaction = await context.Database.BeginTransactionAsync(AbortToken);
        _commands.InsertFault = new SqliteException("disk I/O error", 10);

        // when
        var act = async () =>
            await EfScopeHold.TakeAsync<Scope>(
                context,
                [
                    ["Role", "admin"],
                ],
                _LengthOptions,
                beforeFirstStatement: null,
                AbortToken
            );

        // then
        await act.Should().ThrowAsync<SqliteException>();
    }

    [Fact]
    public async Task should_not_reach_the_save_interceptors_of_the_application()
    {
        // given
        var saves = new CountingSaveInterceptor();
        await using var context = _CreateContext(saves);
        await using var transaction = await context.Database.BeginTransactionAsync(AbortToken);

        // when
        await EfScopeHold.TakeAsync<Scope>(
            context,
            [
                ["Role", "admin"],
            ],
            _LengthOptions,
            beforeFirstStatement: null,
            AbortToken
        );

        // then
        saves.Count.Should().Be(0);
        context.ChangeTracker.Entries().Should().BeEmpty();
    }

    private async Task _HoldAsync(params string?[][] scopes)
    {
        await using var context = _CreateContext();
        await using var transaction = await context.Database.BeginTransactionAsync(AbortToken);
        await EfScopeHold.TakeAsync<Scope>(
            context,
            scopes,
            _LengthOptions,
            beforeFirstStatement: () => _statementsWhenKeysFit.Add(_commands.Scopes.Count),
            AbortToken
        );
        await transaction.CommitAsync(AbortToken);
    }

    private async Task<List<(string Name, string Key, long Revision)>> _ReadAsync()
    {
        await using var context = _CreateContext();
        var rows = await context.Set<Scope>().AsNoTracking().ToListAsync(AbortToken);

        return rows.ConvertAll(x => (x.ProviderName, x.ProviderKey, x.Revision));
    }

    private ScopeDbContext _CreateContext(params IInterceptor[] interceptors)
    {
        return new(
            new DbContextOptionsBuilder<ScopeDbContext>()
                .UseSqlite(_connection)
                .AddInterceptors([_commands, .. interceptors])
                .Options
        );
    }

    private sealed class ScopeDbContext(DbContextOptions<ScopeDbContext> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Scope>(scope =>
            {
                scope.ToTable("Scopes").HasKey(x => new { x.ProviderName, x.ProviderKey });
                scope.Property(x => x.ProviderKey).HasMaxLength(8);

                // The type of the column wins over the length, so any name fits.
                scope.Property(x => x.ProviderName).HasMaxLength(4).HasColumnType("TEXT");
            });
        }
    }

    private sealed class Scope
    {
        public required string ProviderName { get; init; }

        public required string ProviderKey { get; init; }

        public long Revision { get; init; }
    }

    private sealed class CountingSaveInterceptor : SaveChangesInterceptor
    {
        public int Count { get; private set; }

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default
        )
        {
            Count++;

            return ValueTask.FromResult(result);
        }
    }

    /// <summary>Records the hold's statements, and puts a competing row or a fault in front of its insert.</summary>
    private sealed class RecordingInterceptor : DbCommandInterceptor
    {
        public List<(string Sql, string Scope)> Scopes { get; } = [];

        public string? AfterUpdate { get; set; }

        public Exception? InsertFault { get; set; }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default
        )
        {
            if (!command.Parameters.Contains("@scope0"))
            {
                return ValueTask.FromResult(result);
            }

            Scopes.Add(
                (command.CommandText, $"{command.Parameters["@scope0"].Value}/{command.Parameters["@scope1"].Value}")
            );

            if (!command.CommandText.StartsWith("INSERT", StringComparison.Ordinal))
            {
                return ValueTask.FromResult(result);
            }

            if (InsertFault is not null)
            {
                throw InsertFault;
            }

            return ValueTask.FromResult(result);
        }

        public override async ValueTask<int> NonQueryExecutedAsync(
            DbCommand command,
            CommandExecutedEventData eventData,
            int result,
            CancellationToken cancellationToken = default
        )
        {
            if (AfterUpdate is { } sql && command.CommandText.StartsWith("UPDATE", StringComparison.Ordinal))
            {
                AfterUpdate = null;
                await using var competing = command.Connection!.CreateCommand();
                competing.Transaction = command.Transaction;
                competing.CommandText = sql;
                await competing.ExecuteNonQueryAsync(cancellationToken);
            }

            return result;
        }
    }
}
