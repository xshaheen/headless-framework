// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

/// <summary>Runs the failed-job requeue conformance suite against SQLite.</summary>
[Collection<SqliteJobsCoordinationFixture>]
public sealed class SqliteRequeueTests(SqliteJobsCoordinationFixture fixture)
    : JobsRequeueConformanceTests<SqliteJobsCoordinationFixture>(fixture)
{
#pragma warning disable xUnit1004 // The skip records a scenario this provider does not support, as the conformance suites require.
    [Fact(Skip = "SQLite does not support keyed jobs")] // skip: keyed-jobs
    public override Task current_keyed_generation_is_requeued_and_a_superseded_one_is_refused() =>
        base.current_keyed_generation_is_requeued_and_a_superseded_one_is_refused();
#pragma warning restore xUnit1004
}
