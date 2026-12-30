// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Runtime.ExceptionServices;
using Headless.Jobs;
using Headless.Testing.Tests;
using Microsoft.Data.SqlClient;

namespace Tests;

/// <summary>
/// The default fixture on a database with READ_COMMITTED_SNAPSHOT on. Under it a plain read sees the last committed
/// version instead of waiting on a writer's lock, so a join's group gate could read a branch's old status while that
/// branch moves; rerunning the chain and join suite here proves every gate still holds.
/// </summary>
[CollectionDefinition]
public sealed class SqlServerReadCommittedSnapshotFixture
    : SqlServerJobsCoordinationFixture,
        ICollectionFixture<SqlServerReadCommittedSnapshotFixture>
{
    protected override async ValueTask InitializeAsync()
    {
        await base.InitializeAsync();

        await using var connection = new SqlConnection(AdminConnectionString);
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        await using var command = connection.CreateCommand();
        // The option needs the database to itself; nothing else has opened it yet.
        command.CommandText =
            $"ALTER DATABASE [{DatabaseName}] SET READ_COMMITTED_SNAPSHOT ON WITH ROLLBACK IMMEDIATE;";
        await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
    }
}

/// <summary>The decision, signal, and compensation suites under READ_COMMITTED_SNAPSHOT, on a database of their own.</summary>
[CollectionDefinition]
public sealed class SqlServerReadCommittedSnapshotSignalsCollection
    : ICollectionFixture<SqlServerReadCommittedSnapshotFixture>;

[Collection<SqlServerReadCommittedSnapshotFixture>]
public sealed class SqlServerReadCommittedSnapshotChainConformanceTests(SqlServerReadCommittedSnapshotFixture fixture)
    : SqlServerChainConformanceTestsBase<SqlServerReadCommittedSnapshotFixture>(fixture);

[Collection<SqlServerReadCommittedSnapshotFixture>]
public sealed class SqlServerReadCommittedSnapshotWorkflowInstanceConformanceTests(
    SqlServerReadCommittedSnapshotFixture fixture
) : JobsServerWorkflowInstanceConformanceTests<SqlServerReadCommittedSnapshotFixture>(fixture);

[Collection<SqlServerReadCommittedSnapshotFixture>]
public sealed class SqlServerReadCommittedSnapshotStepValuesConformanceTests(
    SqlServerReadCommittedSnapshotFixture fixture
) : JobsServerStepValuesConformanceTests<SqlServerReadCommittedSnapshotFixture>(fixture);

[Collection<SqlServerReadCommittedSnapshotSignalsCollection>]
public sealed class SqlServerReadCommittedSnapshotDecisionConformanceTests(
    SqlServerReadCommittedSnapshotFixture fixture
) : JobsDecisionConformanceTests<SqlServerReadCommittedSnapshotFixture>(fixture);

[Collection<SqlServerReadCommittedSnapshotSignalsCollection>]
public sealed class SqlServerReadCommittedSnapshotSignalConformanceTests(SqlServerReadCommittedSnapshotFixture fixture)
    : JobsSignalConformanceTests<SqlServerReadCommittedSnapshotFixture>(fixture);

[Collection<SqlServerReadCommittedSnapshotSignalsCollection>]
public sealed class SqlServerReadCommittedSnapshotCompensationConformanceTests(
    SqlServerReadCommittedSnapshotFixture fixture
) : JobsCompensationConformanceTests<SqlServerReadCommittedSnapshotFixture>(fixture);

[Collection<SqlServerReadCommittedSnapshotFixture>]
public sealed class SqlServerReadCommittedSnapshotWorkflowDeadlineConformanceTests(
    SqlServerReadCommittedSnapshotFixture fixture
) : SqlServerWorkflowDeadlineConformanceTestsBase<SqlServerReadCommittedSnapshotFixture>(fixture);

[Collection<SqlServerReadCommittedSnapshotFixture>]
public sealed class SqlServerReadCommittedSnapshotPeekTests(SqlServerReadCommittedSnapshotFixture fixture)
    : SqlServerPeekTestsBase<SqlServerReadCommittedSnapshotFixture>(fixture, readsLastCommittedRow: true);

[Collection<SqlServerReadCommittedSnapshotFixture>]
public sealed class SqlServerReadCommittedSnapshotSweepTests(SqlServerReadCommittedSnapshotFixture fixture)
    : SqlServerSweepTestsBase<SqlServerReadCommittedSnapshotFixture>(fixture);

[Collection<SqlServerReadCommittedSnapshotFixture>]
public sealed class SqlServerReadCommittedSnapshotExecutionTimeoutConformanceTests(
    SqlServerReadCommittedSnapshotFixture fixture
) : JobsExecutionTimeoutConformanceTests<SqlServerReadCommittedSnapshotFixture>(fixture);

[Collection<SqlServerReadCommittedSnapshotFixture>]
public sealed class SqlServerReadCommittedSnapshotWorkflowRetryConformanceTests(
    SqlServerReadCommittedSnapshotFixture fixture
) : SqlServerWorkflowRetryConformanceTestsBase<SqlServerReadCommittedSnapshotFixture>(fixture);

[Collection<SqlServerReadCommittedSnapshotFixture>]
public sealed class SqlServerReadCommittedSnapshotServerClaimConformanceTests(
    SqlServerReadCommittedSnapshotFixture fixture
) : JobsServerClaimConformanceTests<SqlServerReadCommittedSnapshotFixture>(fixture);

[Collection<SqlServerReadCommittedSnapshotFixture>]
public sealed class SqlServerReadCommittedSnapshotFixtureTests(SqlServerReadCommittedSnapshotFixture fixture) : TestBase
{
    [Fact]
    public async Task the_database_reads_committed_snapshots()
    {
        await using var connection = new SqlConnection(fixture.AdminConnectionString);
        await connection.OpenAsync(AbortToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT is_read_committed_snapshot_on FROM sys.databases WHERE name = @name;";
        command.Parameters.AddWithValue("@name", fixture.DatabaseName);

        (await command.ExecuteScalarAsync(AbortToken)).Should().Be(true);
    }
}

/// <summary>Runs alone, because it counts every deadlock the process sees.</summary>
[CollectionDefinition(DisableParallelization = true)]
public sealed class SqlServerDeadlockCountingCollection : ICollectionFixture<SqlServerJobsCoordinationFixture>;

/// <summary>
/// With READ_COMMITTED_SNAPSHOT off a reader takes shared locks, so a reader that walks an index while a claim updates
/// the row behind it can close a lock cycle. The due-time index leaves the status out so no claim writes it.
/// </summary>
[Collection<SqlServerDeadlockCountingCollection>]
public sealed class SqlServerLockingReadDeadlockTests(SqlServerJobsCoordinationFixture fixture) : TestBase
{
    private const int _DeadlockVictim = 1205;
    private const int _Rounds = 20;
    private const int _JobsPerRound = 60;

    [Fact]
    public async Task claims_and_reads_that_run_together_never_deadlock()
    {
        var ct = AbortToken;
        await using var first = await fixture.StartHostAsync("deadlock-a", ct);
        await using var second = await fixture.StartPeerHostAsync("deadlock-b", ct);
        var deadlocks = 0;
        // The store retries a deadlock victim, so only the exception as it is thrown shows that one happened.
        void Count(object? sender, FirstChanceExceptionEventArgs args)
        {
            if (args.Exception is SqlException { Number: _DeadlockVictim })
            {
                Interlocked.Increment(ref deadlocks);
            }
        }

        AppDomain.CurrentDomain.FirstChanceException += Count;

        try
        {
            for (var round = 0; round < _Rounds; round++)
            {
                var jobs = Enumerable
                    .Range(0, _JobsPerRound)
                    .Select(_ => new TimeJobEntity
                    {
                        Id = Guid.NewGuid(),
                        Function = "deadlock",
                        ScheduledAt = FixedInstants.LongPast,
                    })
                    .ToArray();
                await first.Persistence.AddTimeJobsAsync(jobs, ct);

                var sweeps = Task.WhenAll(_Sweep(first), _Sweep(second));
                var reads = Task.WhenAll(_Read(first), _Read(second));
                var direct = _ClaimDirect(second);
                await Task.WhenAll(sweeps, reads, direct);

                var claimed = (await sweeps).SelectMany(x => x).Concat(await direct).ToArray();
                claimed.Should().OnlyHaveUniqueItems();
            }
        }
        finally
        {
            AppDomain.CurrentDomain.FirstChanceException -= Count;
        }

        Volatile.Read(ref deadlocks).Should().Be(0);

        Task<Guid[]> _Sweep(StartedJobsHost host) =>
            Task.Run(
                async () =>
                    (await host.Persistence.QueueTimedOutTimeJobsAsync(ct).ToArrayAsync(ct))
                        .Select(x => x.Id)
                        .ToArray(),
                ct
            );

        Task<Guid[]> _ClaimDirect(StartedJobsHost host) =>
            Task.Run(
                async () =>
                {
                    var due = (await host.Persistence.GetEarliestTimeJobsAsync(ct)).Jobs;

                    return (await host.Persistence.QueueTimeJobsAsync(due, ct).ToArrayAsync(ct))
                        .Select(x => x.Id)
                        .ToArray();
                },
                ct
            );

        Task _Read(StartedJobsHost host) =>
            Task.Run(
                async () =>
                {
                    for (var read = 0; read < 5; read++)
                    {
                        await host.Persistence.GetEarliestTimeJobsAsync(ct);
                        await host.Persistence.GetTimeJobsAsync(x => x.ScheduledAt != null, ct);
                    }
                },
                ct
            );
    }
}
