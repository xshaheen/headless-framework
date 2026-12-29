// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

/// <summary>Runs the maximum lateness conformance suite against SQL Server.</summary>
[Collection<SqlServerJobsSchedulingCollection>]
public sealed class SqlServerJobsMaxLatenessConformanceTests(SqlServerJobsCoordinationFixture fixture)
    : JobsMaxLatenessConformanceTests<SqlServerJobsCoordinationFixture>(fixture);
