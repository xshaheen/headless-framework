// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data;
using System.Data.Common;
using AwesomeAssertions.Execution;
using Headless.Jobs;
using Headless.UnitOfWork;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Tests;

/// <summary>Runs the workflow waits and typed external signals conformance suite against PostgreSQL.</summary>
[Collection<PostgreSqlJobsSchedulingCollection>]
public sealed class PostgreSqlSignalConformanceTests(PostgreSqlJobsCoordinationFixture fixture)
    : JobsSignalConformanceTests<PostgreSqlJobsCoordinationFixture>(fixture)
{
    [Fact]
    public async Task postgres_expiry_sweeps_bound_future_only_index_scans_with_statement_timestamp()
    {
        var ct = AbortToken;
        await using var host = await Fixture.StartHostAsync(
            "pg-sweep-plan",
            configureJobs: static jobs =>
            {
                jobs.AddModule<SignalTestModule>();
                jobs.ConfigureScheduler(scheduler => scheduler.MaxUnmatchedSignalReplies = 500);
            },
            runBackgroundServices: false,
            cancellationToken: ct
        );

        var now = host.Services.GetRequiredService<TimeProvider>().GetUtcNow();
        var future = now.AddDays(30);
        await using (
            var db = await host.Services.GetRequiredService<IDbContextFactory<JobsDbContext>>().CreateDbContextAsync(ct)
        )
        {
            for (var i = 0; i < 200; i++)
            {
                db.Set<JobSignalKeyEntity>()
                    .Add(
                        new JobSignalKeyEntity
                        {
                            ScopeKey = "S",
                            SignalName = "pg.plan.unmatched",
                            Occurrence = $"u-{i:D4}",
                            State = JobSignalKeyState.Unmatched,
                            PayloadVersion = "v1",
                            PayloadDigest = new string('a', 64),
                            ReceivedAt = now,
                            EarlyReplyExpiresAt = future.AddSeconds(i),
                        }
                    );
                db.Set<JobSignalKeyEntity>()
                    .Add(
                        new JobSignalKeyEntity
                        {
                            ScopeKey = "S",
                            SignalName = "pg.plan.tombstone",
                            Occurrence = $"t-{i:D4}",
                            State = JobSignalKeyState.Closed,
                            ClosedAt = now,
                            WorkflowDeletedAt = now,
                            TombstoneExpiresAt = future.AddSeconds(i),
                        }
                    );
            }

            await db.SaveChangesAsync(ct);
            await db.Database.ExecuteSqlRawAsync("ANALYZE headless.job_signal_keys;", ct);
        }

        // Sweep deletes nothing on a future-only dataset.
        var swept = await host.Persistence.SweepExpiredSignalKeysAsync(50, ct);
        swept.ExpiredUnmatchedReplies.Should().BeEmpty();
        swept.DeletedTombstones.Should().Be(0);

        // Verify EXPLAIN plans bind statement_timestamp() as an Index Cond on both filtered indexes (0 rows inspected).
        await using var conn = new NpgsqlConnection(Fixture.ConnectionString);
        await conn.OpenAsync(ct);

        async Task<string> explainAsync(string sql)
        {
            await using var cmd = new NpgsqlCommand($"EXPLAIN (ANALYZE, FORMAT TEXT) {sql}", conn);
            var lines = new List<string>();
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                lines.Add(reader.GetString(0));
            }

            return string.Join('\n', lines);
        }

        var unmatchedPlan = await explainAsync(
            """
            WITH doomed AS MATERIALIZED (
                SELECT ctid
                FROM headless.job_signal_keys
                WHERE state = 'Unmatched'
                  AND owner_job_id IS NULL
                  AND early_reply_expires_at IS NOT NULL
                  AND early_reply_expires_at <= statement_timestamp()
                ORDER BY early_reply_expires_at
                LIMIT 50
                FOR UPDATE SKIP LOCKED
            )
            DELETE FROM headless.job_signal_keys AS target
            USING doomed
            WHERE target.ctid = doomed.ctid
            """
        );
        unmatchedPlan.Should().Contain("ix_job_signal_keys_early_reply_expires_at");
        unmatchedPlan.Should().Contain("Index Cond:");
        unmatchedPlan.Should().Contain("CTE Scan on doomed", "the limited search must run once");

        var tombstonePlan = await explainAsync(
            """
            WITH doomed AS MATERIALIZED (
                SELECT ctid
                FROM headless.job_signal_keys
                WHERE owner_job_id IS NULL
                  AND state IN ('Consumed', 'Closed')
                  AND tombstone_expires_at IS NOT NULL
                  AND tombstone_expires_at <= statement_timestamp()
                ORDER BY tombstone_expires_at
                LIMIT 50
                FOR UPDATE SKIP LOCKED
            )
            DELETE FROM headless.job_signal_keys AS target
            USING doomed
            WHERE target.ctid = doomed.ctid
            """
        );
        tombstonePlan.Should().Contain("ix_job_signal_keys_tombstone_expires_at");
        tombstonePlan.Should().Contain("Index Cond:");
        tombstonePlan.Should().Contain("CTE Scan on doomed", "the limited search must run once");
    }

    [Fact]
    public async Task postgres_expiry_sweeps_stay_within_the_batch_size_under_a_rescanning_plan()
    {
        var ct = AbortToken;
        await using var host = await Fixture.StartHostAsync(
            "pg-sweep-batch",
            configureJobs: static jobs => jobs.AddModule<SignalTestModule>(),
            interceptor: new RescanningPlanInterceptor(),
            runBackgroundServices: false,
            cancellationToken: ct
        );

        var expiredAt = host.Services.GetRequiredService<TimeProvider>().GetUtcNow().AddHours(-1);
        await using var db = await host
            .Services.GetRequiredService<IDbContextFactory<JobsDbContext>>()
            .CreateDbContextAsync(ct);

        // One save per pair, so the rows lie on disk in expiry order. The rescanning plan deletes past the limit only
        // while the outer scan meets the rows in the order the subquery returns them.
        for (var i = 0; i < 3; i++)
        {
            db.Set<JobSignalKeyEntity>()
                .Add(
                    new JobSignalKeyEntity
                    {
                        ScopeKey = "S",
                        SignalName = "pg.batch.unmatched",
                        Occurrence = $"u-{i}",
                        State = JobSignalKeyState.Unmatched,
                        PayloadVersion = "v1",
                        PayloadDigest = new string('a', 64),
                        ReceivedAt = expiredAt,
                        EarlyReplyExpiresAt = expiredAt.AddSeconds(i),
                    }
                );
            db.Set<JobSignalKeyEntity>()
                .Add(
                    new JobSignalKeyEntity
                    {
                        ScopeKey = "S",
                        SignalName = "pg.batch.tombstone",
                        Occurrence = $"t-{i}",
                        State = JobSignalKeyState.Closed,
                        ClosedAt = expiredAt,
                        WorkflowDeletedAt = expiredAt,
                        TombstoneExpiresAt = expiredAt.AddSeconds(i),
                    }
                );

            await db.SaveChangesAsync(ct);
        }

        await db.Database.ExecuteSqlRawAsync("ANALYZE headless.job_signal_keys;", ct);

        // Guard against a vacuous pass: under these planner settings an IN subquery that locks its rows runs again for
        // every outer row and skips what the statement already deleted, so LIMIT 1 removes all three.
        await db
            .Database.CreateExecutionStrategy()
            .ExecuteAsync(async () =>
            {
                await using var transaction = await db.Database.BeginTransactionAsync(ct);
                var overDeleted = await db.Database.ExecuteSqlRawAsync(
                    """
                    DELETE FROM headless.job_signal_keys
                    WHERE ctid IN (
                        SELECT ctid
                        FROM headless.job_signal_keys
                        WHERE state = 'Unmatched'
                          AND owner_job_id IS NULL
                          AND early_reply_expires_at IS NOT NULL
                          AND early_reply_expires_at <= statement_timestamp()
                        ORDER BY early_reply_expires_at
                        LIMIT 1
                        FOR UPDATE SKIP LOCKED
                    );
                    """,
                    ct
                );
                overDeleted.Should().Be(3, "the sweep must be tested against the plan that reruns its subquery");
                await transaction.RollbackAsync(ct);
            });

        var swept = await host.Persistence.SweepExpiredSignalKeysAsync(maxBatchSize: 1, ct);

        using var scope = new AssertionScope();
        swept.ExpiredUnmatchedReplies.Should().ContainSingle();
        swept.DeletedTombstones.Should().Be(1);
        (await db.Set<JobSignalKeyEntity>().CountAsync(ct)).Should().Be(4);
    }

    [Fact]
    public async Task postgres_repeatable_read_fences_stale_snapshot_unmatched_quota()
    {
        var ct = AbortToken;
        await using var host = await Fixture.StartHostAsync(
            "pg-rr-quota",
            configureJobs: static jobs =>
            {
                jobs.AddModule<SignalTestModule>();
                jobs.ConfigureScheduler(scheduler => scheduler.MaxUnmatchedSignalReplies = 1);
            },
            runBackgroundServices: false,
            cancellationToken: ct
        );

        var corr = Guid.NewGuid().ToString("N");
        var key = JobsSignalScenarios.PaymentKeyV1;
        var receipt = new PaymentReceipt("rr", 10m);

        // Open a caller-managed REPEATABLE READ unit of work and establish its snapshot BEFORE T2 commits occ1.
        await using var scope = host.Services.CreateAsyncScope();
        await using var db = await scope
            .ServiceProvider.GetRequiredService<IDbContextFactory<JobsDbContext>>()
            .CreateDbContextAsync(ct);
        var uowFactory = scope.ServiceProvider.GetRequiredService<IUnitOfWorkFactory>();

        await uowFactory.RunAsync(
            db,
            async (unit, _) =>
            {
                // First query fixes T1's REPEATABLE READ snapshot at 0 unmatched replies.
                (await db.Set<JobSignalKeyEntity>().CountAsync(ct)).Should().Be(0);

                // Competing transaction T2 commits an unmatched reply, filling the cap (1).
#pragma warning disable HF2002 // The rival signal commits on its own on purpose, to make the snapshot of the unit stale.
                (await host.Scheduler.SignalAsync(key, $"rr-1-{corr}", receipt, ct))
                    .Should()
                    .Be(JobSignalOutcome.Stored);
#pragma warning restore HF2002

                // T1 now tries to send a distinct occurrence under its stale REPEATABLE READ snapshot: the shared
                // quota-bucket write must fence it with a retriable 40001 serialization conflict instead of admitting a
                // 2nd unmatched reply.
                var staleSend = () => unit.Jobs.SignalAsync(key, $"rr-2-{corr}", receipt, ct);
                var ex = await staleSend.Should().ThrowAsync<Exception>();
                var pgEx = _FindPostgresException(ex.Which);
                pgEx.Should()
                    .NotBeNull("stale REPEATABLE READ snapshot must raise PostgreSQL 40001 serialization conflict");
                pgEx!.SqlState.Should().Be(PostgresErrorCodes.SerializationFailure);

                // The snapshot is stale and the transaction aborted: there is nothing to commit.
                await unit.RollbackAsync();
            },
            IsolationLevel.RepeatableRead,
            ct
        );

        // Confirm only 1 unmatched reply exists in the store.
        (await host.Persistence.GetUnmatchedSignalRepliesAsync(10, ct)).Should().ContainSingle();
    }

    private static PostgresException? _FindPostgresException(Exception exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current is PostgresException pgEx)
            {
                return pgEx;
            }
        }

        return null;
    }

    /// <summary>
    /// Leaves the planner only a nested loop that rescans an IN subquery, on every connection EF opens. Table
    /// statistics pick this plan on their own only now and then.
    /// </summary>
    private sealed class RescanningPlanInterceptor : DbConnectionInterceptor
    {
        public override async Task ConnectionOpenedAsync(
            DbConnection connection,
            ConnectionEndEventData eventData,
            CancellationToken cancellationToken = default
        )
        {
            await using var command = connection.CreateCommand();
            command.CommandText = """
                SET enable_hashagg = off;
                SET enable_hashjoin = off;
                SET enable_mergejoin = off;
                SET enable_material = off;
                SET enable_sort = off;
                """;
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
    }
}
