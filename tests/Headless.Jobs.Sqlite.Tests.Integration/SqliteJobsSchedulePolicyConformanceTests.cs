// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

/// <summary>Runs the schedule policy scenarios against SQLite.</summary>
[Collection<SqliteJobsCoordinationFixture>]
public sealed class SqliteJobsSchedulePolicyConformanceTests(SqliteJobsCoordinationFixture fixture)
    : JobsSchedulePolicyConformanceTests<SqliteJobsCoordinationFixture>(fixture)
{
#pragma warning disable xUnit1004 // The skips record scenarios this provider does not support, as the conformance suites require.
    [Fact(Skip = "SQLite does not support idempotent enqueue")] // skip: idempotent-enqueue
    public override Task idempotent_replay() => base.idempotent_replay();

    [Fact(Skip = "SQLite does not support idempotent enqueue")] // skip: idempotent-enqueue
    public override Task unit_of_work_admission() => base.unit_of_work_admission();
#pragma warning restore xUnit1004
}
