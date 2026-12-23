// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Fencing;
using Headless.Jobs;
using Headless.Testing;
using Headless.Testing.Tests;
using Npgsql;

namespace Tests;

/// <summary>
/// Forces a real PostgreSQL <c>40P01</c> deadlock cycle against the waiting-descendant lease slide in
/// <c>RenewTimeJobLeaseAsync</c>, verifying both parent and children renew cleanly.
/// </summary>
[Collection<PostgreSqlJobsClaimsCollection>]
public sealed class PostgreSqlDeadlockRetryTests(PostgreSqlJobsCoordinationFixture fixture) : TestBase
{
    private static readonly TimeSpan _WaitBudget = TimeSpan.FromSeconds(15);

    [Fact]
    public async Task child_lease_slide_survives_real_postgresql_deadlock_and_extends_parent_and_children()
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

        await using var competitor = (NpgsqlConnection)fixture.CreateConnection();
        await competitor.OpenAsync(ct);
        await using var tx = await competitor.BeginTransactionAsync(ct);

        await using var pidCmd = competitor.CreateCommand();
        pidCmd.Transaction = tx;
        pidCmd.CommandText = "SELECT pg_backend_pid();";
        var competitorPid = (int)(await pidCmd.ExecuteScalarAsync(ct))!;

        // Lock childB first so the slide locks childA then blocks on childB; then competitor requests childA -> 40P01.
        await using (var lockSecond = competitor.CreateCommand())
        {
            lockSecond.Transaction = tx;
#pragma warning disable CA2100 // Test SQL built from fixture-qualified table name with parameterized id.
            lockSecond.CommandText =
                $"UPDATE {fixture.QualifiedTimeJobsTable} SET \"description\" = 'competitor-hold' WHERE \"id\" = @id;";
#pragma warning restore CA2100
            lockSecond.Parameters.AddWithValue("id", childB);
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

        try
        {
            await using var lockFirst = competitor.CreateCommand();
            lockFirst.Transaction = tx;
#pragma warning disable CA2100 // Test SQL built from fixture-qualified table name with parameterized id.
            lockFirst.CommandText =
                $"UPDATE {fixture.QualifiedTimeJobsTable} SET \"description\" = 'competitor-deadlock' WHERE \"id\" = @id;";
#pragma warning restore CA2100
            lockFirst.Parameters.AddWithValue("id", childA);
            await lockFirst.ExecuteNonQueryAsync(ct);
            await tx.CommitAsync(ct);
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.DeadlockDetected)
        {
            // PostgreSQL has no DEADLOCK_PRIORITY knob, so either the competitor or the renewal may be picked as 40P01
            // victim; either way the renewal completes with parent and both children extended.
            await tx.RollbackAsync(ct);
        }

        var result = await renewTask;
        result.Should().Be(JobLeaseRenewalResult.Active);

        var (_, parentLease, _, _) = await fixture.ReadTimeJobDetailAsync(parentId, ct);
        var (_, firstLease, _, _) = await fixture.ReadTimeJobDetailAsync(childA, ct);
        var (_, secondLease, _, _) = await fixture.ReadTimeJobDetailAsync(childB, ct);

        parentLease.ExpiresAt.Should().BeAfter(new DateTimeOffset(initialExpiry, TimeSpan.Zero));
        firstLease.ExpiresAt.Should().Be(parentLease.ExpiresAt);
        secondLease.ExpiresAt.Should().Be(parentLease.ExpiresAt);
    }
}
