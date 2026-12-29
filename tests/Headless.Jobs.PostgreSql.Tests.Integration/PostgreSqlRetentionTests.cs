// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

/// <summary>Runs the retention conformance suite against PostgreSql.</summary>
[Collection<PostgreSqlJobsReadsCollection>]
public sealed class PostgreSqlRetentionTests(PostgreSqlJobsCoordinationFixture fixture)
    : JobsServerRetentionConformanceTests<PostgreSqlJobsCoordinationFixture>(fixture);
