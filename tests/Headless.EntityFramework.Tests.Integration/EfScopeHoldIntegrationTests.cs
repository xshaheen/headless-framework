// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data;
using Headless.EntityFramework.Internal;
using Headless.Testing.Tests;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Tests;

/// <summary>Proves on each engine what a scope hold stops, and that a transaction cannot pass it on an old snapshot.</summary>
public abstract class EfScopeHoldIntegrationTests<TFixture>(TFixture fixture) : TestBase
    where TFixture : IRowLockFixture
{
    protected TFixture Fixture { get; } = fixture;

    /// <summary>The isolation level that reads one snapshot for the whole transaction.</summary>
    protected abstract IsolationLevel SnapshotIsolation { get; }

    protected abstract string CreateTableSql { get; }

    /// <summary>Whether the engine itself refused a write because a newer commit changed the row.</summary>
    protected abstract bool IsSnapshotConflict(Exception exception);

    protected abstract void Configure(DbContextOptionsBuilder options);

    [Fact]
    public async Task should_make_a_second_holder_wait_and_then_continue()
    {
        // given
        var scope = await _CreateScopeAsync();
        await using var first = await _BeginAsync();
        await _HoldAsync(first, scope);

        // when
        await using var second = await _BeginAsync();
#pragma warning disable CA2025 // False positive: the hold is awaited below, before its context is disposed.
        var waiting = _HoldAsync(second, scope);
#pragma warning restore CA2025
        await _WaitUntilBlockedAsync();
        await first.Database.CommitTransactionAsync(AbortToken);
        await waiting;
        await second.Database.CommitTransactionAsync(AbortToken);

        // then
        (await _ReadRevisionAsync(scope)).Should().Be(3);
    }

    [Fact]
    public async Task should_let_the_losing_first_writer_of_a_scope_commit()
    {
        // given: neither writer finds the row
        var scope = _NewScope();
        await using var first = await _BeginAsync();
        await using var second = await _BeginAsync();
        await PrepareAsync(second);
        await _HoldAsync(first, scope);

        // when
#pragma warning disable CA2025 // False positive: the hold is awaited below, before its context is disposed.
        var waiting = _HoldAsync(second, scope);
#pragma warning restore CA2025
        await _WaitUntilBlockedAsync();
        await first.Database.CommitTransactionAsync(AbortToken);
        await waiting;
        await second.Database.CommitTransactionAsync(AbortToken);

        // then
        (await _ReadRevisionAsync(scope)).Should().Be(2);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task should_refuse_a_snapshot_older_than_the_last_hold(bool rowIsOlder)
    {
        // given
        var scope = rowIsOlder ? await _CreateScopeAsync() : _NewScope();
        await using var stale = await _BeginAsync(SnapshotIsolation);
        _ = await stale.Set<Scope>().CountAsync(AbortToken);
        await using (var winner = await _BeginAsync())
        {
            await _HoldAsync(winner, scope);
            await winner.Database.CommitTransactionAsync(AbortToken);
        }

        // when
        var act = async () => await _HoldAsync(stale, scope);

        // then
        (await act.Should().ThrowAsync<Exception>())
            .Which.Should()
            .Match<Exception>(x => x is DBConcurrencyException || IsSnapshotConflict(x));
    }

    [Fact]
    public async Task should_hold_disjoint_scopes_concurrently_across_rollbacks_without_deadlocking()
    {
        const int workers = 20;
        const int rounds = 5;

        for (var round = 0; round < rounds; round++)
        {
            var batch = Guid.NewGuid().ToString("N")[..8];
            var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var ready = workers;

            await Task.WhenAll(
                Enumerable
                    .Range(0, workers)
                    .Select(index =>
                        Task.Run(
                            async () =>
                            {
                                var scopeA = $"{batch}-a-{index}";
                                var scopeB = $"{batch}-b-{index}";
                                await using var attempt1 = await _BeginAsync();
                                await using var attempt2 = _CreateContext();
                                await attempt2.Database.OpenConnectionAsync(AbortToken);

                                if (Interlocked.Decrement(ref ready) == 0)
                                {
                                    start.TrySetResult();
                                }

                                await start.Task.WaitAsync(TimeSpan.FromSeconds(30), AbortToken);

                                await _HoldManyAsync(attempt1, scopeA, scopeB);
                                await attempt1.Database.RollbackTransactionAsync(AbortToken);

                                await attempt2.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, AbortToken);
                                await _HoldManyAsync(attempt2, scopeA, scopeB);
                                await attempt2.Database.CommitTransactionAsync(AbortToken);
                            },
                            AbortToken
                        )
                    )
            );

            for (var index = 0; index < workers; index++)
            {
                (await _ReadRevisionAsync($"{batch}-a-{index}")).Should().Be(1);
                (await _ReadRevisionAsync($"{batch}-b-{index}")).Should().Be(1);
            }
        }
    }

    [Fact]
    public async Task should_hold_crossed_gap_scopes_in_two_transactions_without_deadlocking()
    {
        // Deterministic crossed-gap shape: seed "m" and "zz" to create two B-tree gaps; T1 holds "b" then "x"
        // while T2 holds "y" then "a". Key-range locks (HOLDLOCK) deadlock 100% of the time here.
        var batch = Guid.NewGuid().ToString("N")[..8];
        await using (var seed = await _BeginAsync())
        {
            await _HoldManyAsync(seed, $"{batch}-m", $"{batch}-zz");
            await seed.Database.CommitTransactionAsync(AbortToken);
        }

        var arrived = 0;
        var bothReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        async Task runAsync(string firstScope, string secondScope)
        {
            await using var context = await _BeginAsync();
            await _HoldAsync(context, firstScope);

            if (Interlocked.Increment(ref arrived) == 2)
            {
                bothReady.TrySetResult();
            }

            await bothReady.Task.WaitAsync(TimeSpan.FromSeconds(30), AbortToken);
            await _HoldAsync(context, secondScope);
            await context.Database.CommitTransactionAsync(AbortToken);
        }

        await Task.WhenAll(
            Task.Run(() => runAsync($"{batch}-b", $"{batch}-x"), AbortToken),
            Task.Run(() => runAsync($"{batch}-y", $"{batch}-a"), AbortToken)
        );

        (await _ReadRevisionAsync($"{batch}-a")).Should().Be(1);
        (await _ReadRevisionAsync($"{batch}-b")).Should().Be(1);
        (await _ReadRevisionAsync($"{batch}-x")).Should().Be(1);
        (await _ReadRevisionAsync($"{batch}-y")).Should().Be(1);
    }

    /// <summary>Sets the session options under which a duplicate key would end the caller's transaction.</summary>
    protected virtual Task PrepareAsync(DbContext context) => Task.CompletedTask;

    private static string _NewScope() => Guid.NewGuid().ToString("N");

    private async Task<string> _CreateScopeAsync()
    {
        var scope = _NewScope();
        await using var context = await _BeginAsync();
        await _HoldAsync(context, scope);
        await context.Database.CommitTransactionAsync(AbortToken);

        return scope;
    }

    private Task _HoldAsync(DbContext context, string scope) => _HoldManyAsync(context, scope);

    private Task _HoldManyAsync(DbContext context, params string[] scopes)
    {
        return EfScopeHold.TakeAsync<Scope>(
            context,
            scopes.Select(static scope => new string?[] { "Role", scope }),
            ["ScopeOptions.NameLength", "ScopeOptions.KeyLength"],
            beforeFirstStatement: null,
            AbortToken
        );
    }

    private async Task<long> _ReadRevisionAsync(string scope)
    {
        await using var context = _CreateContext();

        return await context
            .Set<Scope>()
            .Where(x => x.ProviderKey == scope)
            .Select(x => x.Revision)
            .SingleAsync(AbortToken);
    }

    private async Task<ScopeDbContext> _BeginAsync(IsolationLevel isolation = IsolationLevel.ReadCommitted)
    {
        var context = _CreateContext();
        await context.Database.BeginTransactionAsync(isolation, AbortToken);

        return context;
    }

    private ScopeDbContext _CreateContext()
    {
        var options = new DbContextOptionsBuilder<ScopeDbContext>();
        Configure(options);

        return new(options.Options);
    }

    private async Task _WaitUntilBlockedAsync()
    {
        await using var context = _CreateContext();

        while (await context.Database.SqlQueryRaw<int>(Fixture.BlockedSessionsSql).SingleAsync(AbortToken) == 0)
        {
            AbortToken.ThrowIfCancellationRequested();
        }
    }

    public override async ValueTask InitializeAsync()
    {
        await base.InitializeAsync();
        await using var context = _CreateContext();
        await context.Database.ExecuteSqlRawAsync(CreateTableSql, AbortToken);
    }

    private sealed class ScopeDbContext(DbContextOptions<ScopeDbContext> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Scope>(scope =>
            {
                scope.ToTable("EfScopeHoldScopes");
                scope.HasKey(x => new { x.ProviderName, x.ProviderKey });
                scope.Property(x => x.ProviderName).HasMaxLength(64);
                scope.Property(x => x.ProviderKey).HasMaxLength(64);
            });
        }
    }

    private sealed class Scope
    {
        public required string ProviderName { get; init; }

        public required string ProviderKey { get; init; }

        public long Revision { get; init; }
    }
}

public sealed class PostgreSqlEfScopeHoldTests(PostgreSqlRowLockFixture fixture)
    : EfScopeHoldIntegrationTests<PostgreSqlRowLockFixture>(fixture),
        IClassFixture<PostgreSqlRowLockFixture>
{
    protected override IsolationLevel SnapshotIsolation => IsolationLevel.RepeatableRead;

    protected override bool IsSnapshotConflict(Exception exception) =>
        exception.GetBaseException() is PostgresException { SqlState: PostgresErrorCodes.SerializationFailure };

    protected override string CreateTableSql => """
        CREATE TABLE IF NOT EXISTS "EfScopeHoldScopes" (
            "ProviderName" varchar(64) NOT NULL,
            "ProviderKey" varchar(64) NOT NULL,
            "Revision" bigint NOT NULL,
            PRIMARY KEY ("ProviderName", "ProviderKey")
        )
        """;

    protected override void Configure(DbContextOptionsBuilder options) => options.UseNpgsql(Fixture.ConnectionString);
}

public sealed class SqlServerEfScopeHoldTests(SqlServerLockingRowLockFixture fixture)
    : EfScopeHoldIntegrationTests<SqlServerLockingRowLockFixture>(fixture),
        IClassFixture<SqlServerLockingRowLockFixture>
{
    protected override IsolationLevel SnapshotIsolation => IsolationLevel.Snapshot;

    protected override bool IsSnapshotConflict(Exception exception) =>
        exception.GetBaseException() is SqlException { Number: 3960 };

    protected override string CreateTableSql => """
        IF OBJECT_ID(N'EfScopeHoldScopes') IS NULL
            CREATE TABLE EfScopeHoldScopes (
                ProviderName nvarchar(64) NOT NULL,
                ProviderKey nvarchar(64) NOT NULL,
                Revision bigint NOT NULL,
                PRIMARY KEY NONCLUSTERED (ProviderName, ProviderKey)
            )
        """;

    protected override void Configure(DbContextOptionsBuilder options) =>
        options.UseSqlServer(Fixture.ConnectionString);

    protected override Task PrepareAsync(DbContext context) =>
        context.Database.ExecuteSqlRawAsync("SET XACT_ABORT ON", AbortToken);
}
