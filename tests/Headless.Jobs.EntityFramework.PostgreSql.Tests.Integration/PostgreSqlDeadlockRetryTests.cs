// Copyright (c) Mahmoud Shaheen. All rights reserved.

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
        var initialExpiry = DateTime.UtcNow.AddMinutes(1);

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
        await using var tx = await competitor.BeginTransactionAsync(ct);

        // Delay the competitor's deadlock detector so the renewal backend (default 1s deadlock_timeout) detects the
        // cycle first and is deterministically aborted with 40P01 while the competitor commits cleanly.
        await using (var timeoutCmd = competitor.CreateCommand())
        {
            timeoutCmd.Transaction = tx;
            timeoutCmd.CommandText = "SET LOCAL deadlock_timeout = '30s';";
            await timeoutCmd.ExecuteNonQueryAsync(ct);
        }

        await using var pidCmd = competitor.CreateCommand();
        pidCmd.Transaction = tx;
        pidCmd.CommandText = "SELECT pg_backend_pid();";
        var competitorPid = (int)(await pidCmd.ExecuteScalarAsync(ct))!;

        await using (var lockSecond = competitor.CreateCommand())
        {
            lockSecond.Transaction = tx;
#pragma warning disable CA2100 // Test SQL built from fixture-qualified table name with parameterized id.
            lockSecond.CommandText =
                $"UPDATE {fixture.QualifiedTimeJobsTable} SET \"description\" = 'competitor-hold' WHERE \"id\" = @id;";
#pragma warning restore CA2100
            lockSecond.Parameters.AddWithValue("id", secondChild);
            await lockSecond.ExecuteNonQueryAsync(ct);
        }

        var renewTask = host.Persistence.RenewTimeJobLeaseAsync(
            JobsLeaseTables.TimeJob(parentId, 1),
            owner,
            slideDescendants: true,
            ct
        );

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
            conditionExpression: "the child lease slide to block on the competitor transaction"
        );

        // Request firstChild without catching 40P01: the renewal must be the victim, so this update and commit must succeed.
        await using (var lockFirst = competitor.CreateCommand())
        {
            lockFirst.Transaction = tx;
#pragma warning disable CA2100 // Test SQL built from fixture-qualified table name with parameterized id.
            lockFirst.CommandText =
                $"UPDATE {fixture.QualifiedTimeJobsTable} SET \"description\" = 'competitor-deadlock' WHERE \"id\" = @id;";
#pragma warning restore CA2100
            lockFirst.Parameters.AddWithValue("id", firstChild);
            await lockFirst.ExecuteNonQueryAsync(ct);
        }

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

        parentLease.ExpiresAt.Should().BeAfter(new DateTimeOffset(initialExpiry, TimeSpan.Zero));
        firstLease.ExpiresAt.Should().Be(parentLease.ExpiresAt);
        secondLease.ExpiresAt.Should().Be(parentLease.ExpiresAt);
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
}
