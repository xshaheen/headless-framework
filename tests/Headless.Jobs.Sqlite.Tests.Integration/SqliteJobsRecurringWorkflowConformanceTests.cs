// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

/// <summary>Runs the recurring workflow conformance suite against SQLite.</summary>
[Collection<SqliteJobsCoordinationFixture>]
public sealed class SqliteJobsRecurringWorkflowConformanceTests(SqliteJobsCoordinationFixture fixture)
    : JobsRecurringWorkflowConformanceTests<SqliteJobsCoordinationFixture>(fixture);
