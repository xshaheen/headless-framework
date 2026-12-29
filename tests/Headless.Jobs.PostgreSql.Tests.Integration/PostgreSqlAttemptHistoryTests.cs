// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

/// <summary>Runs the attempt-history conformance suite against PostgreSql.</summary>
[Collection<PostgreSqlJobsCoordinationFixture>]
public sealed class PostgreSqlAttemptHistoryTests(PostgreSqlJobsCoordinationFixture fixture)
    : JobsServerAttemptHistoryConformanceTests<PostgreSqlJobsCoordinationFixture>(fixture);
