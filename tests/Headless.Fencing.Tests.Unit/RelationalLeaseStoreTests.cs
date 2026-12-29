// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data;
using System.Data.Common;
using Headless.Fencing;
using Headless.Sql;
using Headless.Sql.PostgreSql;
using Headless.Testing.Tests;
using Headless.UnitOfWork;

namespace Tests;

public sealed class RelationalLeaseStoreTests : TestBase
{
    private static readonly DateTimeOffset _ExpiresAt = new(2026, 6, 1, 12, 5, 0, TimeSpan.Zero);

    [Fact]
    public async Task should_not_cache_uncommitted_higher_generation_or_bypass_caller_transaction_with_superseded_cache()
    {
        // given — simulate a committed read vs an uncommitted transactional read
        var key = new LeaseKey("", "job", "order-1");
        var generationReturned = 2L;
        var liveReturned = 1;
        var connection = new FencedRowsTests.ScriptedDbConnection(_ => new FencedRowsTests.ScriptedDbDataReader([
            [generationReturned, (short)FencingTable.Active, liveReturned],
        ]));
        var store = _CreateStore(connection);
        await using var tx = await connection.BeginTransactionAsync(AbortToken);

        // when — inside an open transaction, row shows uncommitted gen 2 -> Stale
        var insideTx = await store.GetStatusAsync(key, generation: 1, connection, tx, AbortToken);
        await tx.RollbackAsync(AbortToken);

        // After rollback, the database row is still gen 1 and live.
        generationReturned = 1L;
        var afterRollback = await store.GetStatusAsync(key, generation: 1, AbortToken);
        var onConnAfterRollback = await store.GetStatusAsync(
            key,
            generation: 1,
            connection,
            transaction: null,
            AbortToken
        );

        // Now populate _superseded via a committed read (no transaction) observing gen 2.
        generationReturned = 2L;
        (await store.GetStatusAsync(key, generation: 1, AbortToken)).Should().Be(LeaseFenceStatus.Stale);

        // Inside a snapshot transaction whose consistent view still sees gen 1, GetStatusAsync must query the
        // transaction instead of short-circuiting from _superseded.
        generationReturned = 1L;
        await using var snapshotTx = await connection.BeginTransactionAsync(IsolationLevel.RepeatableRead, AbortToken);
        var insideSnapshot = await store.GetStatusAsync(key, generation: 1, connection, snapshotTx, AbortToken);

        // then
        insideTx.Should().Be(LeaseFenceStatus.Stale);
        afterRollback.Should().Be(LeaseFenceStatus.Current);
        onConnAfterRollback.Should().Be(LeaseFenceStatus.Current);
        insideSnapshot.Should().Be(LeaseFenceStatus.Current);
    }

    [Fact]
    public async Task should_return_granted_for_same_holder_in_allowed_mode_without_rechecking_the_clock()
    {
        // given — command 1 (_grantSql) refuses a live row held by "node-1"; if command 2 re-checked the clock, it
        // would see expiry having passed (0) and return Held instead of Granted
        var key = new LeaseKey("", "job", "order-1");
        var call = 0;
        var connection = new FencedRowsTests.ScriptedDbConnection(cmd =>
        {
            call++;

            if (call == 1)
            {
                // Result set 1 (locked read): generation, state, expiresAt, takeoverCount, holder.
                // Result set 2 (fenced update): applied=0 (refused because the row is live).
                return new FencedRowsTests.ScriptedDbDataReader(
                    [
                        [4L, (short)FencingTable.Active, _ExpiresAt, 2, "node-1"],
                    ],
                    [
                        [0],
                    ]
                );
            }

            // If the second statement still selects a CASE WHEN clock check as column 0, return 0 (expired) to trigger
            // the double-clock-read bug; if it reads only (progress, progress_contract), return those two columns.
            if (cmd.CommandText.Contains("CASE WHEN", StringComparison.OrdinalIgnoreCase))
            {
                return new FencedRowsTests.ScriptedDbDataReader([
                    [0, new byte[] { 1, 2, 3 }, "cursor/v1"],
                ]);
            }

            return new FencedRowsTests.ScriptedDbDataReader([
                [new byte[] { 1, 2, 3 }, "cursor/v1"],
            ]);
        });
        var store = _CreateStore(connection);

        // when
        var result = await store.GrantAsync(
            key,
            TimeSpan.FromMinutes(5),
            new LeaseGrantOptions { Holder = "node-1", Takeover = LeaseTakeover.Allowed },
            AbortToken
        );

        // then
        result.Status.Should().Be(LeaseGrantStatus.Granted);
        result.Lease!.Generation.Should().Be(4);
        result.TakeoverCount.Should().Be(2);
        result.Progress.Should().NotBeNull();
        result.Progress!.Contract.Should().Be("cursor/v1");
        result.Progress.Payload.ToArray().Should().Equal(1, 2, 3);
    }

    [Fact]
    public async Task should_return_expired_for_same_holder_in_after_sweep_mode_without_a_third_liveness_query()
    {
        // given — command 1 (_grantAfterSweepSql) refuses an active row held by "node-1"; command 2 (_regrantSql)
        // judges liveness and finds it expired (0). No third _holderLiveSql command should run.
        var key = new LeaseKey("", "job", "order-1");
        var call = 0;
        var connection = new FencedRowsTests.ScriptedDbConnection(_ =>
        {
            call++;

            if (call == 1)
            {
                return new FencedRowsTests.ScriptedDbDataReader(
                    [
                        [5L, (short)FencingTable.Active, _ExpiresAt, 1, "node-1"],
                    ],
                    [
                        [0],
                    ]
                );
            }

            if (call == 2)
            {
                return new FencedRowsTests.ScriptedDbDataReader([
                    [0, DBNull.Value, DBNull.Value],
                ]);
            }

            throw new InvalidOperationException("Unexpected third command after _RegrantAsync judged row expired.");
        });
        var store = _CreateStore(connection);

        // when
        var result = await store.GrantAsync(
            key,
            TimeSpan.FromMinutes(5),
            new LeaseGrantOptions { Holder = "node-1", Takeover = LeaseTakeover.AfterSweep },
            AbortToken
        );

        // then
        result.Status.Should().Be(LeaseGrantStatus.Expired);
        result.HolderGeneration.Should().Be(5);
        result.TakeoverCount.Should().Be(1);
        call.Should().Be(2);
    }

    private static RelationalLeaseStore _CreateStore(FencedRowsTests.ScriptedDbConnection connection)
    {
        var dialect = new FencedRowsTests.RecordingDialect(PostgreSqlDialect.Instance, connection);
        var table = new FencingTable(dialect, "headless");
        var storage = new RelationalFencingStorage(
            dialect,
            "Headless.Fencing.Tests",
            () => dialect.CreateConnection("Host=stub"),
            30,
            table,
            static (_, _, _) => throw new NotSupportedException(),
            FencingReadDialect.PostgreSql
        );

        return new RelationalLeaseStore(storage, Substitute.For<IUnitOfWorkFactory>(), TimeProvider.System);
    }
}
