// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

/// <summary>Runs the job-inspector conformance suite against SQL Server.</summary>
[Collection<SqlServerJobsReadsCollection>]
public sealed class SqlServerJobInspectorTests(SqlServerJobsCoordinationFixture fixture)
    : JobsServerInspectorConformanceTests<SqlServerJobsCoordinationFixture>(fixture);
