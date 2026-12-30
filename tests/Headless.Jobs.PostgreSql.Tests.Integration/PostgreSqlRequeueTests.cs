// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

/// <summary>Runs the failed-job requeue conformance suite against PostgreSQL.</summary>
[Collection<PostgreSqlJobsClaimsCollection>]
public sealed class PostgreSqlRequeueTests(PostgreSqlJobsCoordinationFixture fixture)
    : JobsServerRequeueConformanceTests<PostgreSqlJobsCoordinationFixture>(fixture);
