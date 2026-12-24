// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data;
using Headless.Jobs;
using Headless.UnitOfWork;
using Microsoft.EntityFrameworkCore;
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
            SELECT ctid
            FROM headless.job_signal_keys
            WHERE state = 'Unmatched'
              AND owner_job_id IS NULL
              AND early_reply_expires_at IS NOT NULL
              AND early_reply_expires_at <= statement_timestamp()
            ORDER BY early_reply_expires_at
            LIMIT 50
            FOR UPDATE SKIP LOCKED
            """
        );
        unmatchedPlan.Should().Contain("ix_job_signal_keys_early_reply_expires_at");
        unmatchedPlan.Should().Contain("Index Cond:");

        var tombstonePlan = await explainAsync(
            """
            SELECT ctid
            FROM headless.job_signal_keys
            WHERE owner_job_id IS NULL
              AND state IN ('Consumed', 'Closed')
              AND tombstone_expires_at IS NOT NULL
              AND tombstone_expires_at <= statement_timestamp()
            ORDER BY tombstone_expires_at
            LIMIT 50
            FOR UPDATE SKIP LOCKED
            """
        );
        tombstonePlan.Should().Contain("ix_job_signal_keys_tombstone_expires_at");
        tombstonePlan.Should().Contain("Index Cond:");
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

        // The unit begins inside the context's strategy, as an application that configures retries must.
        await db
            .Database.CreateExecutionStrategy()
            .ExecuteAsync(async () =>
            {
                await using var unit = await uowFactory.BeginAsync(db, IsolationLevel.RepeatableRead, ct);

                // First query fixes T1's REPEATABLE READ snapshot at 0 unmatched replies.
                (await db.Set<JobSignalKeyEntity>().CountAsync(ct)).Should().Be(0);

                // Competing transaction T2 commits an unmatched reply, filling the cap (1).
                (await host.Scheduler.SignalAsync(key, $"rr-1-{corr}", receipt, ct))
                    .Should()
                    .Be(JobSignalOutcome.Stored);

                // T1 now tries to send a distinct occurrence under its stale REPEATABLE READ snapshot: the shared
                // quota-bucket write must fence it with a retriable 40001 serialization conflict instead of admitting a
                // 2nd unmatched reply.
                var staleSend = () => unit.Jobs.SignalAsync(key, $"rr-2-{corr}", receipt, ct);
                var ex = await staleSend.Should().ThrowAsync<Exception>();
                var pgEx = _FindPostgresException(ex.Which);
                pgEx.Should()
                    .NotBeNull("stale REPEATABLE READ snapshot must raise PostgreSQL 40001 serialization conflict");
                pgEx!.SqlState.Should().Be(PostgresErrorCodes.SerializationFailure);
            });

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
}
