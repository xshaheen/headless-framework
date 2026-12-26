// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Testing.Tests;
using Microsoft.Data.SqlClient;

namespace Tests;

/// <summary>
/// The default fixture on a database with READ_COMMITTED_SNAPSHOT on. Under it a plain read sees the last committed
/// version instead of waiting on a writer's lock, so a join's group gate could read a branch's old status while that
/// branch moves; rerunning the chain and join suite here proves every gate still holds.
/// </summary>
[UsedImplicitly]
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
) : JobsWorkflowInstanceConformanceTests<SqlServerReadCommittedSnapshotFixture>(fixture);

[Collection<SqlServerReadCommittedSnapshotFixture>]
public sealed class SqlServerReadCommittedSnapshotStepValuesConformanceTests(
    SqlServerReadCommittedSnapshotFixture fixture
) : JobsStepValuesConformanceTests<SqlServerReadCommittedSnapshotFixture>(fixture);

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
) : JobsWorkflowDeadlineConformanceTests<SqlServerReadCommittedSnapshotFixture>(fixture);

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
