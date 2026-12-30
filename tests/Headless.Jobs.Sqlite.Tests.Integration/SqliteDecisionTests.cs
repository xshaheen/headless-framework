// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

/// <summary>Runs the decision conformance suite against SQLite.</summary>
[Collection<SqliteJobsCoordinationFixture>]
public sealed class SqliteDecisionTests(SqliteJobsCoordinationFixture fixture)
    : JobsDecisionConformanceTests<SqliteJobsCoordinationFixture>(fixture);
