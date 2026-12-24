// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

/// <summary>Runs the cron overlap-policy conformance suite against SQL Server.</summary>
[Collection<SqlServerJobsSchedulingCollection>]
public sealed class SqlServerOverlapTests(SqlServerJobsCoordinationFixture fixture)
    : JobsOverlapConformanceTests<SqlServerJobsCoordinationFixture>(fixture);
