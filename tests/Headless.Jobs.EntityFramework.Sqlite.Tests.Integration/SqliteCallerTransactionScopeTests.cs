// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

/// <summary>Runs the caller transaction scope conformance suite against SQLite.</summary>
[Collection<SqliteJobsCoordinationFixture>]
public sealed class SqliteCallerTransactionScopeTests(SqliteJobsCoordinationFixture fixture)
    : JobsCallerTransactionScopeConformanceTests<SqliteJobsCoordinationFixture>(fixture)
{
#pragma warning disable xUnit1004 // Each skip names a capability SQLite lacks or the issue that holds the scenario back.
    [Fact(Skip = "An open read on the SQLite file can keep a claimed job from starting (#2881)")]
    public override Task a_due_job_enqueued_in_a_scope_that_rolls_back_runs() =>
        base.a_due_job_enqueued_in_a_scope_that_rolls_back_runs();

    [Fact(Skip = "SQLite cannot create a recurring job at run time")] // skip: runtime-cron-creation
    public override Task a_recurring_job_created_and_paused_in_a_scope_that_rolls_back_is_kept() =>
        base.a_recurring_job_created_and_paused_in_a_scope_that_rolls_back_is_kept();
#pragma warning restore xUnit1004
}
