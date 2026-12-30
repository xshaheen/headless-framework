// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Buffers.Binary;
using System.Data.Common;
using System.Diagnostics;
using Headless.Hosting;
using Headless.Jobs;
using Headless.Jobs.Internal;
using Headless.Sql.PostgreSql;
using Headless.Testing;
using Headless.Testing.Testcontainers;
using Microsoft.Extensions.Time.Testing;
using Npgsql;

namespace Tests;

[Collection<JobsKeyLockPostgreSqlFixture>]
public sealed class PostgreSqlKeyLockTests(JobsKeyLockPostgreSqlFixture fixture)
    : JobsKeyLockConformanceTests(() => new NpgsqlConnection(fixture.ConnectionString), PostgreSqlDialect.Instance)
{
    protected override string CountLocksSql =>
        "SELECT count(*)::int FROM pg_locks WHERE pid = pg_backend_pid() AND locktype = 'advisory'";

    protected override string TryLockSql => "SELECT pg_try_advisory_xact_lock(@key)";
    protected override string ReadLockTimeoutSql => "SHOW lock_timeout";
    protected override string SetLockTimeoutSql => "SET LOCAL lock_timeout = '7s'";
    protected override string CreateProbeTableSql => "CREATE TEMP TABLE jobs_key_lock_probe (id int)";
    protected override string ProbeTable => "jobs_key_lock_probe";

    protected override object LockResource(byte[] digest) => BinaryPrimitives.ReadInt64LittleEndian(digest);

    [Fact]
    public async Task a_future_test_clock_should_not_exhaust_the_lock_budget()
    {
        var fake = new FakeTimeProvider(new DateTimeOffset(2200, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var clock = await PostgreSqlTestClock.CreateAsync(fixture, fake, AbortToken);
        await using var connection = new NpgsqlConnection(clock.ConnectionString);
        await connection.OpenAsync(AbortToken);
        await using var transaction = await connection.BeginTransactionAsync(AbortToken);
        await JobsKeyLock.AcquireRunsAsync(_Session(connection, transaction), [Guid.NewGuid()], AbortToken);
    }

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
    public async Task contended_batch_sleeps_on_the_server()
    {
        await using var blocker = new NpgsqlConnection(fixture.ConnectionString);
        await blocker.OpenAsync(AbortToken);
        await using var blockingTransaction = await blocker.BeginTransactionAsync(AbortToken);
        var id = Guid.NewGuid();
        await JobsKeyLock.AcquireRunsAsync(_Session(blocker, blockingTransaction), [id], AbortToken);
        await using var waiter = new NpgsqlConnection(fixture.ConnectionString);
        await waiter.OpenAsync(AbortToken);
        await using var waitingTransaction = await waiter.BeginTransactionAsync(AbortToken);
        var pid = waiter.ProcessID;
        await Task.WhenAll(acquireAsync(), observeAsync());

        async Task acquireAsync() =>
            await JobsKeyLock.AcquireRunsAsync(_Session(waiter, waitingTransaction), [id], AbortToken);

        async Task observeAsync()
        {
            try
            {
                await using var observer = new NpgsqlConnection(fixture.ConnectionString);
                await observer.OpenAsync(AbortToken);
                await using var command = observer.CreateCommand();
                command.CommandText = "SELECT wait_event FROM pg_stat_activity WHERE pid = @pid";
                var parameter = command.CreateParameter();
                parameter.ParameterName = "@pid";
                parameter.Value = pid;
                command.Parameters.Add(parameter);
                await Eventually.UntilAsync(
                    cancellationToken => command.ExecuteScalarAsync(cancellationToken),
                    waitEvent => Equals(waitEvent, "PgSleep"),
                    TimeSpan.FromSeconds(10),
                    TimeSpan.FromMilliseconds(20)
                );
            }
            finally
            {
                await blockingTransaction.RollbackAsync(AbortToken);
            }
        }
    }

    private static JobsSession _Session(DbConnection connection, DbTransaction transaction) =>
        new(
            connection,
            transaction,
            new JobsRelationalTables(PostgreSqlDialect.Instance, HeadlessStorageDefaults.Schema),
            30
        );
}
