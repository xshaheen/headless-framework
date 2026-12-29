// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Headless.Hosting;
using Headless.Jobs;
using Headless.Jobs.Internal;
using Headless.Sql;
using Headless.Testing;
using Headless.Testing.Tests;

namespace Tests;

public abstract class JobsKeyLockConformanceTests(Func<DbConnection> createConnection, ISqlDialect dialect) : TestBase
{
    private readonly JobsRelationalTables _tables = new(dialect, HeadlessStorageDefaults.Schema);

    protected abstract string CountLocksSql { get; }
    protected abstract string TryLockSql { get; }
    protected abstract string ReadLockTimeoutSql { get; }
    protected abstract string SetLockTimeoutSql { get; }
    protected abstract string CreateProbeTableSql { get; }
    protected abstract string ProbeTable { get; }
    protected abstract object LockResource(byte[] digest);

    public virtual async Task bulk_locks_every_distinct_run_until_the_caller_ends_its_transaction(bool commit)
    {
        // Exceed SQL Server's 2,100-parameter limit and exercise the complete bulk payload.
        var ids = Enumerable.Range(1, 2200).Select(i => new Guid(i, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0)).ToArray();
        await using var context = await _BeginAsync();
        await JobsKeyLock.AcquireRunsAsync(context.Session, ids.AsEnumerable().Reverse().Concat(ids), AbortToken);
        context.Transaction.Connection.Should().BeSameAs(context.Connection, "locking must not end the caller's unit");
        (await _ScalarAsync(context, CountLocksSql)).Should().Be(ids.Length);
        foreach (var id in new[] { ids[0], ids[1000], ids[^1] })
        {
            (await _CanAcquireRunAsync(id)).Should().BeFalse();
        }

        if (commit)
        {
            await context.Transaction.CommitAsync(AbortToken);
        }
        else
        {
            await context.Transaction.RollbackAsync(AbortToken);
        }

        await using var next = await _BeginAsync();
        await JobsKeyLock.AcquireRunsAsync(next.Session, ids, AbortToken);
        (await _ScalarAsync(next, CountLocksSql)).Should().Be(ids.Length);
    }

    public virtual async Task contention_stops_at_the_first_unavailable_run_in_sorted_order()
    {
        var ids = new[] { Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid() }.Order().ToArray();
        await using var blocker = await _BeginAsync();
        await JobsKeyLock.AcquireRunsAsync(blocker.Session, [ids[1]], AbortToken);
        await using var waiter = await _BeginAsync();
        await Task.WhenAll(acquireAsync(), observeAsync());

        (await _ScalarAsync(waiter, CountLocksSql)).Should().Be(3);

        async Task acquireAsync() =>
            await JobsKeyLock.AcquireRunsAsync(waiter.Session, ids.AsEnumerable().Reverse(), AbortToken);

        async Task observeAsync()
        {
            try
            {
                await Eventually.UntilAsync(
                    _ => _CanAcquireRunAsync(ids[0]),
                    acquirable => !acquirable,
                    TimeSpan.FromSeconds(10),
                    TimeSpan.FromMilliseconds(50)
                );

                (await _CanAcquireRunAsync(ids[2])).Should().BeTrue();
            }
            finally
            {
                await blocker.Transaction.RollbackAsync(AbortToken);
            }
        }
    }

    // A short budget keeps these cases fast; the default only changes how long production writers wait.
    private static readonly TimeSpan _ShortLockTimeout = TimeSpan.FromMilliseconds(2500);

    // The server spends the budget on its own clock and the test measures it on the host's, so allow for the two clocks
    // drifting apart. A wait that ends early by the server's own clock is a defect, not tolerance.
    private static readonly TimeSpan _ClockTolerance = TimeSpan.FromMilliseconds(100);

    public virtual async Task contention_timeout_preserves_caller_work_and_timeout_policy(bool keyed)
    {
        var id = Guid.NewGuid();
        var scope = new JobKeyScope("lock-timeout");
        var key = new JobKey(Guid.NewGuid().ToString("N"));
        await using var blocker = await _BeginAsync();
        await _AcquireAsync(blocker);

        await using var waiter = await _BeginAsync();
        await _ScalarAsync(waiter, SetLockTimeoutSql);
        var policy = await _ScalarAsync(waiter, ReadLockTimeoutSql);
        // A lock owned before the helper call must survive an ordinary contention timeout.
        var previousId = Guid.NewGuid();
        await JobsKeyLock.AcquireRunsAsync(waiter.Session, [previousId], AbortToken);
        await _ScalarAsync(waiter, CreateProbeTableSql);
        await _ScalarAsync(waiter, $"INSERT INTO {ProbeTable} (id) VALUES (1)");

        // wall-clock: the database server times the lock wait, so only real time shows its budget
        var elapsed = Stopwatch.StartNew();
        var acquire = async () => await _AcquireAsync(waiter);
        await acquire.Should().ThrowExactlyAsync<TimeoutException>();
        elapsed.Elapsed.Should().BeGreaterThanOrEqualTo(_ShortLockTimeout - _ClockTolerance);
        elapsed.Elapsed.Should().BeLessThan(_ShortLockTimeout * 3);
        waiter.Transaction.Connection.Should().BeSameAs(waiter.Connection, "a timeout must not end the caller's unit");
        (await _ScalarAsync(waiter, ReadLockTimeoutSql)).Should().Be(policy);
        (await _CanAcquireRunAsync(previousId)).Should().BeFalse();
        await _ScalarAsync(waiter, $"INSERT INTO {ProbeTable} (id) VALUES (2)");
        await waiter.CommitAsync(AbortToken);
        Convert
            .ToInt32(await _ScalarAsync(waiter, $"SELECT COUNT(*) FROM {ProbeTable}"), CultureInfo.InvariantCulture)
            .Should()
            .Be(2);
        await _ScalarAsync(waiter, $"DROP TABLE {ProbeTable}");

        Task _AcquireAsync(CallerUnit unit) =>
            keyed
                ? JobsKeyLock.AcquireAsync(unit.Session, scope, key, _ShortLockTimeout, AbortToken)
                : JobsKeyLock.AcquireRunsAsync(unit.Session, [id], _ShortLockTimeout, AbortToken);
    }

    public virtual async Task batch_shares_one_timeout_budget_across_contended_runs()
    {
        var ids = new[] { Guid.NewGuid(), Guid.NewGuid() }.Order().ToArray();
        await using var first = await _BeginAsync();
        await JobsKeyLock.AcquireRunsAsync(first.Session, [ids[0]], AbortToken);
        await using var second = await _BeginAsync();
        await JobsKeyLock.AcquireRunsAsync(second.Session, [ids[1]], AbortToken);
        await using var waiter = await _BeginAsync();

        // The first lock frees halfway through the budget. A shared budget ends at one budget; a fresh budget per
        // lock would end half a budget later, past the upper bound.
        var budget = _ShortLockTimeout * 2;
        // wall-clock: the database server times the lock wait, so only real time shows its budget
        var elapsed = Stopwatch.StartNew();
        await Task.WhenAll(assertTimeoutAsync(), releaseFirstAsync());
        elapsed.Elapsed.Should().BeGreaterThanOrEqualTo(budget - _ClockTolerance);
        elapsed.Elapsed.Should().BeLessThan(budget * 1.3);
        (await _ScalarAsync(waiter, CountLocksSql)).Should().Be(1);

        async Task assertTimeoutAsync()
        {
            var acquire = async () =>
                await JobsKeyLock.AcquireRunsAsync(waiter.Session, ids.AsEnumerable().Reverse(), budget, AbortToken);
            await acquire.Should().ThrowExactlyAsync<TimeoutException>();
        }

        async Task releaseFirstAsync()
        {
            // real-wait: the budget is counted by the database server's own lock-timeout clock, and the first lock must free at half of it; no host fake moves the server's timer
            await Task.Delay(budget / 2, AbortToken);
            await first.Transaction.RollbackAsync(AbortToken);
        }
    }

    private async Task<CallerUnit> _BeginAsync()
    {
        var connection = createConnection();
        await connection.OpenAsync(AbortToken);
        var transaction = await connection.BeginTransactionAsync(AbortToken);

        return new CallerUnit(connection, transaction, new JobsSession(connection, transaction, _tables, 30));
    }

    private static async Task<object?> _ScalarAsync(CallerUnit unit, string sql)
    {
        await using var command = unit.Connection.CreateCommand();
        // The waiter commits and then reads on the same connection, outside any transaction.
        command.Transaction = unit.Committed ? null : unit.Transaction;
        command.CommandText = sql;
        return await command.ExecuteScalarAsync(AbortToken);
    }

    private async Task<bool> _CanAcquireRunAsync(Guid id)
    {
        await using var unit = await _BeginAsync();
        await using var command = unit.Connection.CreateCommand();
        command.Transaction = unit.Transaction;
        command.CommandText = TryLockSql;
        var parameter = command.CreateParameter();
        parameter.ParameterName = "@key";
        parameter.Value = LockResource(SHA256.HashData(Encoding.UTF8.GetBytes("jobs:run:" + id.ToString("D"))));
        command.Parameters.Add(parameter);
        return (bool)(await command.ExecuteScalarAsync(AbortToken))!;
    }

    private sealed record CallerUnit(DbConnection Connection, DbTransaction Transaction, JobsSession Session)
        : IAsyncDisposable
    {
        // Not every provider detaches a transaction from its connection once it committed.
        public bool Committed { get; private set; }

        public async Task CommitAsync(CancellationToken cancellationToken)
        {
            await Transaction.CommitAsync(cancellationToken);
            Committed = true;
        }

        public async ValueTask DisposeAsync()
        {
            await Transaction.DisposeAsync();
            await Connection.DisposeAsync();
        }
    }
}
