// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

/// <summary>Runs the workflow-deadline conformance suite against SQLite.</summary>
[Collection<SqliteJobsCoordinationFixture>]
public sealed class SqliteWorkflowDeadlineTests(SqliteJobsCoordinationFixture fixture)
    : JobsWorkflowDeadlineConformanceTests<SqliteJobsCoordinationFixture>(fixture);
