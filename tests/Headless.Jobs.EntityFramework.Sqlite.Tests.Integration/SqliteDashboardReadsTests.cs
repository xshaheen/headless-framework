// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

/// <summary>Runs the dashboard-reads conformance suite against SQLite.</summary>
[Collection<SqliteJobsCoordinationFixture>]
public sealed class SqliteDashboardReadsTests(SqliteJobsCoordinationFixture fixture)
    : JobsDashboardReadsConformanceTests<SqliteJobsCoordinationFixture>(fixture)
{
#pragma warning disable xUnit1004 // Each skip records a scenario this provider does not support, as the conformance suites require.
    [Fact(Skip = "SQLite does not support keyed jobs")] // skip: keyed-jobs
    public override Task a_search_matches_function_id_business_key_and_description_literally_ignoring_case() =>
        base.a_search_matches_function_id_business_key_and_description_literally_ignoring_case();

    [Fact(Skip = "SQLite does not support keyed jobs")] // skip: keyed-jobs
    public override Task a_superseded_keyed_job_and_a_chain_member_are_not_actionable() =>
        base.a_superseded_keyed_job_and_a_chain_member_are_not_actionable();

    // On SQLite two changes of a row close together can leave the same change marker: an insert and a requeue within one
    // second, or a claim and a progress write within one millisecond. These scenarios expect the second one to be later.
    [Fact(Skip = "SQLite can stamp two changes of a row with one marker")] // skip: change-marker-advances
    public override Task a_cancel_scope_keeps_a_running_run_that_reported_progress_after_confirm() =>
        base.a_cancel_scope_keeps_a_running_run_that_reported_progress_after_confirm();

    [Fact(Skip = "SQLite can stamp two changes of a row with one marker")] // skip: change-marker-advances
    public override Task a_delete_applies_only_while_the_marker_is_unchanged() =>
        base.a_delete_applies_only_while_the_marker_is_unchanged();
#pragma warning restore xUnit1004
}
