// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

/// <summary>Runs the stored job progress conformance suite against PostgreSql.</summary>
[Collection<PostgreSqlJobsCoordinationFixture>]
public sealed class PostgreSqlProgressTests(PostgreSqlJobsCoordinationFixture fixture)
    : JobsProgressConformanceTests<PostgreSqlJobsCoordinationFixture>(fixture);
