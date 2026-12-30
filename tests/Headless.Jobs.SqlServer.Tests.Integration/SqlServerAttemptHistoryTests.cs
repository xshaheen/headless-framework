// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

/// <summary>Runs the attempt-history conformance suite against SqlServer.</summary>
[Collection<SqlServerJobsCoordinationFixture>]
public sealed class SqlServerAttemptHistoryTests(SqlServerJobsCoordinationFixture fixture)
    : JobsServerAttemptHistoryConformanceTests<SqlServerJobsCoordinationFixture>(fixture);
