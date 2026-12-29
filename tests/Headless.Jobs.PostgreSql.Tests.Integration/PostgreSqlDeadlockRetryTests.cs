// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Headless.Fencing;
using Headless.Jobs;
using Headless.Testing;
using Headless.Testing.Tests;
using Npgsql;

namespace Tests;

/// <summary>
/// Forces a real PostgreSQL <c>40P01</c> deadlock where the waiting-descendant lease slide in
/// <c>RenewTimeJobLeaseAsync</c> is deterministically chosen as the victim (via <c>SET LOCAL deadlock_timeout</c> on
/// the competitor), proving PostgreSQL renewals retry <c>40P01</c> and extend both parent and children.
/// </summary>
[Collection<PostgreSqlJobsClaimsCollection>]
public sealed class PostgreSqlDeadlockRetryTests(PostgreSqlJobsCoordinationFixture fixture) : TestBase
{
    private static readonly TimeSpan _WaitBudget = TimeSpan.FromSeconds(15);

    [Fact]
    public async Task child_lease_slide_retries_real_postgresql_deadlock_and_extends_parent_and_children()
    {
        var ct = AbortToken;
        await using var host = await fixture.StartHostAsync("pg-deadlock-child-slide", ct);
        var owner = host.OwnerTag;
        var parentId = Guid.NewGuid();
        var childA = Guid.NewGuid();
        var childB = Guid.NewGuid();
        // wall-clock: the real store judges lease expiry against PostgreSQL's clock_timestamp().
        var initialExpiry = DateTimeOffset.UtcNow.AddMinutes(1);

        await fixture.SeedTimeJobAsync(
            parentId,
            "pg-deadlock-parent",
            (int)JobStatus.InProgress,
            owner,
            ct,
            lockedUntil: initialExpiry
        );
        await fixture.SeedTimeJobAsync(
            childA,
            "pg-deadlock-child-a",
            (int)JobStatus.Idle,
            owner,
            ct,
            lockedUntil: initialExpiry
        );
        await fixture.SeedTimeJobAsync(
            childB,
            "pg-deadlock-child-b",
            (int)JobStatus.Idle,
            owner,
            ct,
            lockedUntil: initialExpiry
        );
        await fixture.ExecuteSqlAsync(
            $"UPDATE {fixture.QualifiedTimeJobsTable} SET \"parent_id\" = @parentId WHERE \"id\" IN (@a, @b);",
            ct,
            ("@parentId", parentId),
            ("@a", childA),
            ("@b", childB)
        );

        // Read the two children in PostgreSQL's own scan order so the slide locks firstChild before secondChild.
        var orderedChildren = await _ReadChildrenInScanOrderAsync(parentId, ct);
        orderedChildren.Should().HaveCount(2);
        var firstChild = orderedChildren[0];
        var secondChild = orderedChildren[1];

        var deadlocksBefore = await _ReadDeadlockCountAsync(ct);

        await using var competitor = (NpgsqlConnection)fixture.CreateConnection();
        await competitor.OpenAsync(ct);
        var (competitorPid, transaction) = await _BeginSurvivingTransactionAsync(competitor, ct);
        await using var tx = transaction;

        await _ExecuteAsync(
            competitor,
            tx,
            $"UPDATE {fixture.QualifiedTimeJobsTable} SET \"description\" = 'competitor-hold' WHERE \"id\" = @id;",
            secondChild,
            ct
        );

        var renewTask = host.Persistence.RenewTimeJobLeaseAsync(
            JobsLeaseTables.TimeJob(parentId, 1),
            owner,
            slideDescendants: true,
            ct
        );

        await _WaitUntilBlockedByAsync(competitorPid, ct);

        // Request firstChild without catching 40P01: the renewal must be the victim, so this update and commit must succeed.
        await _ExecuteAsync(
            competitor,
            tx,
            $"UPDATE {fixture.QualifiedTimeJobsTable} SET \"description\" = 'competitor-deadlock' WHERE \"id\" = @id;",
            firstChild,
            ct
        );

        await tx.CommitAsync(ct);

        var result = await renewTask;
        result.Should().Be(JobLeaseRenewalResult.Active);

        // PostgreSQL updates pg_stat_database asynchronously at transaction end; wait for the counter to flush.
        await Eventually.UntilAsync(
            async token => await _ReadDeadlockCountAsync(token) > deadlocksBefore,
            _WaitBudget,
            TimeSpan.FromMilliseconds(20),
            cancellationToken: ct,
            conditionExpression: "PostgreSQL to record the real 40P01 deadlock in pg_stat_database"
        );

        var (_, parentLease, _, _) = await fixture.ReadTimeJobDetailAsync(parentId, ct);
        var (_, firstLease, _, _) = await fixture.ReadTimeJobDetailAsync(firstChild, ct);
        var (_, secondLease, _, _) = await fixture.ReadTimeJobDetailAsync(secondChild, ct);

        parentLease.ExpiresAt.Should().BeAfter(initialExpiry);
        firstLease.ExpiresAt.Should().Be(parentLease.ExpiresAt);
        secondLease.ExpiresAt.Should().Be(parentLease.ExpiresAt);
    }

    [Fact]
    public async Task cron_occurrence_requeue_retries_real_postgresql_deadlock()
    {
        var ct = AbortToken;
        await using var host = await fixture.StartHostAsync("pg-deadlock-cron-requeue", ct);
        var (cronId, occurrenceId) = (Guid.NewGuid(), Guid.NewGuid());
        await fixture.SeedCronJobAsync(cronId, "pg-deadlock-cron", "* * * * *", NodeDeathPolicy.Retry, ct);
        await fixture.SeedCronOccurrenceAsync(
            occurrenceId,
            cronId,
            (int)JobStatus.Failed,
            ownerId: null,
            NodeDeathPolicy.Retry,
            lockedUntil: null,
            FixedInstants.LongPast,
            ct
        );
        var deadlocksBefore = await _ReadDeadlockCountAsync(ct);

        await using var competitor = (NpgsqlConnection)fixture.CreateConnection();
        await competitor.OpenAsync(ct);
        var (competitorPid, tx) = await _BeginSurvivingTransactionAsync(competitor, ct);
        await using var transaction = tx;

        // The requeue locks the definition first and then waits for the occurrence the competitor holds.
        await _ExecuteAsync(
            competitor,
            tx,
            $"UPDATE {fixture.QualifiedCronJobOccurrencesTable} SET \"retry_count\" = 1 WHERE \"id\" = @id;",
            occurrenceId,
            ct
        );
        var requeueTask = host.Persistence.RequeueCronJobOccurrenceAsync(occurrenceId, traceParent: null, ct);
        await _WaitUntilBlockedByAsync(competitorPid, ct);
        await _ExecuteAsync(
            competitor,
            tx,
            $"UPDATE {fixture.QualifiedCronJobsTable} SET \"description\" = 'competitor' WHERE \"id\" = @id;",
            cronId,
            ct
        );
        await tx.CommitAsync(ct);

        (await requeueTask).Should().Be(JobRequeueOutcome.Requeued);
        (await fixture.ReadCronOccurrenceAsync(occurrenceId, ct)).Status.Should().Be((int)JobStatus.Idle);
        (await _ReadDeadlockCountAsync(ct))
            .Should()
            .BeGreaterThan(deadlocksBefore, "PostgreSQL must resolve a real 40P01 deadlock");
    }

    // Delays the competitor's deadlock detector, so the store's backend (default 1s deadlock_timeout) detects the cycle
    // first and is deterministically aborted with 40P01 while the competitor commits cleanly.
    private static async Task<(int Pid, NpgsqlTransaction Transaction)> _BeginSurvivingTransactionAsync(
        NpgsqlConnection competitor,
        CancellationToken ct
    )
    {
        var tx = await competitor.BeginTransactionAsync(ct);
        await using var command = competitor.CreateCommand();
        command.Transaction = tx;
        command.CommandText = "SET LOCAL deadlock_timeout = '30s';";
        await command.ExecuteNonQueryAsync(ct);
        command.CommandText = "SELECT pg_backend_pid();";

        return ((int)(await command.ExecuteScalarAsync(ct))!, tx);
    }

    private static async Task _ExecuteAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        string sql,
        Guid id,
        CancellationToken ct
    )
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
#pragma warning disable CA2100 // Test SQL built from fixture-qualified table names with a parameterized id.
        command.CommandText = sql;
#pragma warning restore CA2100
        command.Parameters.AddWithValue("id", id);
        await command.ExecuteNonQueryAsync(ct);
    }

    private async Task _WaitUntilBlockedByAsync(int competitorPid, CancellationToken ct)
    {
        await Eventually.UntilAsync(
            async token =>
            {
                await using var monitor = (NpgsqlConnection)fixture.CreateConnection();
                await monitor.OpenAsync(token);
                await using var cmd = monitor.CreateCommand();
                cmd.CommandText = "SELECT COUNT(*) FROM pg_stat_activity WHERE @pid = ANY(pg_blocking_pids(pid));";
                cmd.Parameters.AddWithValue("pid", competitorPid);
                return Convert.ToInt32(await cmd.ExecuteScalarAsync(token), CultureInfo.InvariantCulture) > 0;
            },
            _WaitBudget,
            TimeSpan.FromMilliseconds(20),
            cancellationToken: ct,
            conditionExpression: "the store call to block on the competitor transaction"
        );
    }

    private async Task<List<Guid>> _ReadChildrenInScanOrderAsync(Guid parentId, CancellationToken ct)
    {
        var ids = new List<Guid>();
        await using var conn = (NpgsqlConnection)fixture.CreateConnection();
        await conn.OpenAsync(ct);
        await using var cmd = conn.CreateCommand();
#pragma warning disable CA2100 // Test SQL built from fixture-qualified table name with parameterized parentId.
        cmd.CommandText = $"SELECT \"id\" FROM {fixture.QualifiedTimeJobsTable} WHERE \"parent_id\" = @parentId;";
#pragma warning restore CA2100
        cmd.Parameters.AddWithValue("parentId", parentId);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            ids.Add(reader.GetGuid(0));
        }

        return ids;
    }

    private async Task<long> _ReadDeadlockCountAsync(CancellationToken ct)
    {
        await using var conn = (NpgsqlConnection)fixture.CreateConnection();
        await conn.OpenAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText =
            "SELECT pg_stat_clear_snapshot(), deadlocks FROM pg_stat_database WHERE datname = current_database();";
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        await reader.ReadAsync(ct);
        return reader.GetInt64(1);
    }

    [Fact]
    public async Task guarded_delete_acquires_run_lock_before_time_job_row_lock()
    {
        var ct = AbortToken;
        await using var host = await fixture.StartHostAsync("pg-guarded-delete-lock-order", ct);

        var jobId = Guid.NewGuid();
        await fixture.SeedTimeJobAsync(jobId, "pg-guarded-delete", (int)JobStatus.InProgress, host.OwnerTag, ct);
        await fixture.ExecuteSqlAsync(
            $"UPDATE {fixture.QualifiedTimeJobsTable} SET \"cancel_requested\" = true WHERE \"id\" = @id;",
            ct,
            ("@id", jobId)
        );

        var runLockKey = BinaryPrimitives.ReadInt64LittleEndian(
            SHA256.HashData(Encoding.UTF8.GetBytes("jobs:run:" + jobId.ToString("D")))
        );

        // Peer holds the advisory run lock first (matching UpdateTimeJobsAsync / ScheduleKeyedTimeJobAsync / AddTimeJobsAsync).
        await using var peer = (NpgsqlConnection)fixture.CreateConnection();
        await peer.OpenAsync(ct);
        await using var peerTx = await peer.BeginTransactionAsync(ct);
        int peerPid;
        await using (
            var lockCmd = new NpgsqlCommand("SELECT pg_backend_pid(), pg_advisory_xact_lock(@key);", peer, peerTx)
        )
        {
            lockCmd.Parameters.AddWithValue("key", runLockKey);
            peerPid = Convert.ToInt32(
                await lockCmd.ExecuteScalarAsync(ct),
                System.Globalization.CultureInfo.InvariantCulture
            );
        }

        var deleteTask = host.Persistence.RemoveCancelRequestedTimeJobAsync(jobId, ct);

        try
        {
            // Wait until the guarded delete is actively polling JobsKeyLock.AcquireRunsAsync for the peer's advisory lock.
            await Eventually.UntilAsync(
                async token =>
                {
                    await using var monitor = (NpgsqlConnection)fixture.CreateConnection();
                    await monitor.OpenAsync(token);
                    await using var cmd = new NpgsqlCommand(
                        """
                        SELECT 1
                        FROM pg_stat_activity
                        WHERE datname = current_database()
                          AND pid <> pg_backend_pid()
                          AND pid <> @peerPid
                          AND state = 'active'
                          AND query LIKE '%pg_try_advisory_xact_lock%'
                        LIMIT 1;
                        """,
                        monitor
                    );
                    cmd.Parameters.AddWithValue("peerPid", peerPid);
                    return await cmd.ExecuteScalarAsync(token) is not null;
                },
                _WaitBudget,
                TimeSpan.FromMilliseconds(20),
                cancellationToken: ct,
                conditionExpression: "guarded delete to wait on the advisory run lock"
            );

            // If guarded delete took the row lock before the advisory run lock, this FOR UPDATE NOWAIT from the
            // advisory-lock holder fails immediately with 55P03 (proving the lock-order inversion).
            await using var rowProbe = new NpgsqlCommand(
                $"SELECT \"id\" FROM {fixture.QualifiedTimeJobsTable} WHERE \"id\" = @id FOR UPDATE NOWAIT;",
                peer,
                peerTx
            );
            rowProbe.Parameters.AddWithValue("id", jobId);
            (await rowProbe.ExecuteScalarAsync(ct)).Should().Be(jobId);
        }
        finally
        {
            await peerTx.RollbackAsync(ct);
        }

        (await deleteTask).Should().BeTrue();
    }
}
