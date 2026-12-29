// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

/// <summary>Runs the caller transaction scope conformance suite against SQLite.</summary>
[Collection<SqliteJobsCoordinationFixture>]
public sealed class SqliteCallerTransactionScopeTests(SqliteJobsCoordinationFixture fixture)
    : JobsCallerTransactionScopeConformanceTests<SqliteJobsCoordinationFixture>(fixture)
{
#pragma warning disable xUnit1004 // The skip records a scenario this provider does not support, as the conformance suites require.
    [Fact(Skip = "SQLite cannot create a recurring job at run time")] // skip: runtime-cron-creation
    public override Task a_recurring_job_created_and_paused_in_a_scope_that_rolls_back_is_kept() =>
        base.a_recurring_job_created_and_paused_in_a_scope_that_rolls_back_is_kept();
#pragma warning restore xUnit1004
}
