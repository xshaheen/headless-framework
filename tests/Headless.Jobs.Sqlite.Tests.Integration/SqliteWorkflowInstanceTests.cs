// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

/// <summary>Runs the workflow-instance conformance suite against SQLite.</summary>
[Collection<SqliteJobsCoordinationFixture>]
public sealed class SqliteWorkflowInstanceTests(SqliteJobsCoordinationFixture fixture)
    : JobsWorkflowInstanceConformanceTests<SqliteJobsCoordinationFixture>(fixture);
