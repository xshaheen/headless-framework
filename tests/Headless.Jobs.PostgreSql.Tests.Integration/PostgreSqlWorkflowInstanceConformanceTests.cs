// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

/// <summary>Runs the workflow instance conformance suite against PostgreSQL.</summary>
[Collection<PostgreSqlJobsSchedulingCollection>]
public sealed class PostgreSqlWorkflowInstanceConformanceTests(PostgreSqlJobsCoordinationFixture fixture)
    : JobsServerWorkflowInstanceConformanceTests<PostgreSqlJobsCoordinationFixture>(fixture);
