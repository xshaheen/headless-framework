// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

/// <summary>Runs the run-now and delayed store-clock enqueue conformance suite against PostgreSQL.</summary>
[Collection<PostgreSqlJobsCoordinationFixture>]
public sealed class PostgreSqlStoreClockEnqueueTests(PostgreSqlJobsCoordinationFixture fixture)
    : JobsServerStoreClockEnqueueConformanceTests<PostgreSqlJobsCoordinationFixture>(fixture);
