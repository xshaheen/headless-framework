// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

/// <summary>Runs the dashboard-deletes conformance suite against SQLite.</summary>
[Collection<SqliteJobsCoordinationFixture>]
public sealed class SqliteDashboardDeletesTests(SqliteJobsCoordinationFixture fixture)
    : JobsDashboardDeletesConformanceTests<SqliteJobsCoordinationFixture>(fixture)
{
#pragma warning disable xUnit1004 // The skip records a scenario this provider does not support, as the conformance suites require.
    [Fact(Skip = "SQLite does not support keyed jobs")] // skip: keyed-jobs
    public override Task a_force_delete_keeps_a_running_keyed_job_with_cancel_requested() =>
        base.a_force_delete_keeps_a_running_keyed_job_with_cancel_requested();
#pragma warning restore xUnit1004
}
