// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

/// <summary>Runs the database-clock ownership conformance suite against SQL Server (expects <c>GETUTCDATE()</c>).</summary>
[Collection<SqlServerJobsReadsCollection>]
public sealed class SqlServerDatabaseClockConformanceTests(SqlServerJobsCoordinationFixture fixture)
    : JobsServerDatabaseClockConformanceTests<SqlServerJobsCoordinationFixture>(fixture);
