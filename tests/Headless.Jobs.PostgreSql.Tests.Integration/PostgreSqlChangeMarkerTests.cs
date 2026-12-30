// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

/// <summary>Runs the change-marker conformance suite against PostgreSql.</summary>
[Collection<PostgreSqlJobsCoordinationFixture>]
public sealed class PostgreSqlChangeMarkerTests(PostgreSqlJobsCoordinationFixture fixture)
    : JobsServerChangeMarkerConformanceTests<PostgreSqlJobsCoordinationFixture>(fixture);
