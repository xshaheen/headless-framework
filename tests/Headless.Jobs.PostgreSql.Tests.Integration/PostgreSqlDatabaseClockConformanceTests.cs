// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

/// <summary>Runs the database-clock ownership conformance suite against Postgres (expects <c>now()</c>).</summary>
[Collection<PostgreSqlJobsReadsCollection>]
public sealed class PostgreSqlDatabaseClockConformanceTests(PostgreSqlJobsCoordinationFixture fixture)
    : JobsServerDatabaseClockConformanceTests<PostgreSqlJobsCoordinationFixture>(fixture);
