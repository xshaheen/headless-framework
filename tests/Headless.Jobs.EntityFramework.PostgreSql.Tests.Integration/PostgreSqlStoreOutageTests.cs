// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

/// <summary>Runs the store outage conformance suite against PostgreSql.</summary>
[Collection<PostgreSqlJobsCoordinationFixture>]
public sealed class PostgreSqlStoreOutageTests(PostgreSqlJobsCoordinationFixture fixture)
    : JobsStoreOutageConformanceTests<PostgreSqlJobsCoordinationFixture>(fixture);
