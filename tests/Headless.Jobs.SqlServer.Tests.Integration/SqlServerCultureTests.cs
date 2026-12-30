// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

/// <summary>Runs the persisted job culture conformance suite against SQL Server.</summary>
[Collection<SqlServerJobsCoordinationFixture>]
public sealed class SqlServerCultureTests(SqlServerJobsCoordinationFixture fixture)
    : JobsCultureConformanceTests<SqlServerJobsCoordinationFixture>(fixture);
