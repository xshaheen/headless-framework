// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;
using Headless.Hosting;
using Headless.Jobs;
using Headless.Jobs.Internal;
using Headless.Sql.SqlServer;
using Headless.UnitOfWork;
using Microsoft.Data.SqlClient;

namespace Tests;

[Collection<JobsKeyLockSqlServerFixture>]
public sealed class SqlServerKeyLockTests(JobsKeyLockSqlServerFixture fixture)
    : JobsKeyLockConformanceTests(() => new SqlConnection(fixture.ConnectionString), SqlServerDialect.Instance)
{
    protected override string CountLocksSql =>
        "SELECT COUNT(*) FROM sys.dm_tran_locks WHERE request_session_id = @@SPID AND resource_type = 'APPLICATION'";

    protected override string TryLockSql => """
        DECLARE @result int;
        EXEC @result = sys.sp_getapplock @Resource=@key, @LockMode='Exclusive', @LockOwner='Transaction', @LockTimeout=0;
        SELECT CAST(CASE WHEN @result >= 0 THEN 1 ELSE 0 END AS bit);
        """;

    protected override string ReadLockTimeoutSql => "SELECT @@LOCK_TIMEOUT";
    protected override string SetLockTimeoutSql => "SET LOCK_TIMEOUT 7000";
    protected override string CreateProbeTableSql => "CREATE TABLE #jobs_key_lock_probe (id int)";
    protected override string ProbeTable => "#jobs_key_lock_probe";

    protected override object LockResource(byte[] digest) => "jobs:key:" + Convert.ToHexStringLower(digest);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public override Task bulk_locks_every_distinct_run_until_the_caller_ends_its_transaction(bool commit) =>
        base.bulk_locks_every_distinct_run_until_the_caller_ends_its_transaction(commit);

    [Fact]
    public override Task contention_stops_at_the_first_unavailable_run_in_sorted_order() =>
        base.contention_stops_at_the_first_unavailable_run_in_sorted_order();

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public override Task contention_timeout_preserves_caller_work_and_timeout_policy(bool keyed) =>
        base.contention_timeout_preserves_caller_work_and_timeout_policy(keyed);

    [Fact]
    public override Task batch_shares_one_timeout_budget_across_contended_runs() =>
        base.batch_shares_one_timeout_budget_across_contended_runs();

    [Fact]
    public async Task sp_getapplock_deadlock_victim_throws_retryable_deadlock_db_exception()
    {
        var ct = AbortToken;
        var idA = Guid.NewGuid();
        var idB = Guid.NewGuid();

        await using var connectionA = new SqlConnection(fixture.ConnectionString);
        await using var connectionB = new SqlConnection(fixture.ConnectionString);
        await connectionA.OpenAsync(ct);
        await connectionB.OpenAsync(ct);
        await using var txA = await connectionA.BeginTransactionAsync(ct);
        await using var txB = await connectionB.BeginTransactionAsync(ct);

        await using (var priority = connectionB.CreateCommand())
        {
            priority.Transaction = (SqlTransaction)txB;
            priority.CommandText = "SET DEADLOCK_PRIORITY LOW;";
            await priority.ExecuteNonQueryAsync(ct);
        }

        var sessionA = _Session(connectionA, txA);
        var sessionB = _Session(connectionB, txB);

        await JobsKeyLock.AcquireRunsAsync(sessionA, [idA], TimeSpan.FromSeconds(15), ct);
        await JobsKeyLock.AcquireRunsAsync(sessionB, [idB], TimeSpan.FromSeconds(15), ct);

        // Request each other's held application lock concurrently so SQL Server chooses the low-priority session as
        // the sp_getapplock deadlock victim (return code -3) and grants the other.
#pragma warning disable CA2025 // Both concurrent lock waits are awaited in try/finally before their connections are disposed.
        var waitA = JobsKeyLock.AcquireRunsAsync(sessionA, [idB], TimeSpan.FromSeconds(15), ct);
        var waitB = JobsKeyLock.AcquireRunsAsync(sessionB, [idA], TimeSpan.FromSeconds(15), ct);
#pragma warning restore CA2025

        Exception? capturedB = null;
        try
        {
            await waitB;
        }
        catch (Exception ex)
        {
            capturedB = ex;
        }
        finally
        {
            await txB.RollbackAsync(ct);
            await waitA;
            await txA.RollbackAsync(ct);
        }

        var victim = capturedB.Should().BeAssignableTo<DbException>().Subject;
        victim.IsTransient.Should().BeTrue();
        RelationalTransientFaults.IsTransient(victim, ct).Should().BeTrue();
        // The store's own replay filter.
        victim.Should().BeOfType<JobsKeyLockDeadlockException>();
    }

    private static JobsSession _Session(DbConnection connection, DbTransaction transaction) =>
        new(
            connection,
            transaction,
            new JobsRelationalTables(SqlServerDialect.Instance, HeadlessStorageDefaults.Schema),
            30
        );
}
