// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

/// <summary>Runs the retry delay conformance suite against PostgreSql.</summary>
[Collection<PostgreSqlJobsCoordinationFixture>]
public sealed class PostgreSqlRetryDelayTests(PostgreSqlJobsCoordinationFixture fixture)
    : JobsRetryDelayConformanceTests<PostgreSqlJobsCoordinationFixture>(fixture);
