// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

/// <summary>Runs the step-values conformance suite against SQLite.</summary>
[Collection<SqliteJobsCoordinationFixture>]
public sealed class SqliteStepValuesTests(SqliteJobsCoordinationFixture fixture)
    : JobsStepValuesConformanceTests<SqliteJobsCoordinationFixture>(fixture);
