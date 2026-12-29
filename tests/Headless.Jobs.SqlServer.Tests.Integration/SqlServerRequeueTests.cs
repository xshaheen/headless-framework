// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

/// <summary>Runs the failed-job requeue conformance suite against SQL Server.</summary>
[Collection<SqlServerJobsClaimsCollection>]
public sealed class SqlServerRequeueTests(SqlServerJobsCoordinationFixture fixture)
    : JobsServerRequeueConformanceTests<SqlServerJobsCoordinationFixture>(fixture);
