// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

/// <summary>Runs the database-clock ownership conformance suite against SQL Server (expects <c>GETUTCDATE()</c>).</summary>
[Collection<SqlServerJobsCoordinationFixture>]
public sealed class SqlServerDatabaseClockConformanceTests(SqlServerJobsCoordinationFixture fixture)
    : SqlServerDatabaseClockConformanceTestsBase<SqlServerJobsCoordinationFixture>(fixture);

/// <summary>The SqlServer overrides of the shared suite, run on both the default and the retrying-strategy fixture.</summary>
public abstract class SqlServerDatabaseClockConformanceTestsBase<TFixture>(TFixture fixture)
    : JobsDatabaseClockConformanceTests<TFixture>(fixture)
    where TFixture : SqlServerJobsCoordinationFixture;
