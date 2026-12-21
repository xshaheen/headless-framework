// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

/// <summary>Runs the persisted job culture conformance suite against PostgreSQL.</summary>
[Collection<PostgreSqlJobsCoordinationFixture>]
public sealed class PostgreSqlCultureTests(PostgreSqlJobsCoordinationFixture fixture)
    : JobsCultureConformanceTests<PostgreSqlJobsCoordinationFixture>(fixture);
