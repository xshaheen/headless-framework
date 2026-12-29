// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

/// <summary>Runs the coordinated atomic-enqueue conformance suite against SQL Server.</summary>
[Collection<SqlServerJobsCoordinationFixture>]
public sealed class SqlServerEnqueueAtomicityTests(SqlServerJobsCoordinationFixture fixture)
    : JobsServerEnqueueAtomicityConformanceTests<SqlServerJobsCoordinationFixture>(fixture);
