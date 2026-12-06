// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

/// <summary>Runs the coordinated atomic-enqueue conformance suite against Postgres.</summary>
[Collection<PostgreSqlJobsCoordinationFixture>]
public sealed class PostgreSqlEnqueueAtomicityTests(PostgreSqlJobsCoordinationFixture fixture)
    : JobsEnqueueAtomicityConformanceTests<PostgreSqlJobsCoordinationFixture>(fixture);
