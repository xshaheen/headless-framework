// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

/// <summary>Runs the workflow-retry conformance suite against SQLite.</summary>
[Collection<SqliteJobsCoordinationFixture>]
public sealed class SqliteWorkflowRetryTests(SqliteJobsCoordinationFixture fixture)
    : JobsWorkflowRetryConformanceTests<SqliteJobsCoordinationFixture>(fixture);
