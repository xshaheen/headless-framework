// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

/// <summary>Runs the job-inspector conformance suite against PostgreSQL.</summary>
[Collection<PostgreSqlJobsReadsCollection>]
public sealed class PostgreSqlJobInspectorTests(PostgreSqlJobsCoordinationFixture fixture)
    : JobsServerInspectorConformanceTests<PostgreSqlJobsCoordinationFixture>(fixture);
