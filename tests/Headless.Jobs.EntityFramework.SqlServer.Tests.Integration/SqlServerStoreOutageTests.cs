// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

/// <summary>Runs the store outage conformance suite against SqlServer.</summary>
[Collection<SqlServerJobsCoordinationFixture>]
public sealed class SqlServerStoreOutageTests(SqlServerJobsCoordinationFixture fixture)
    : JobsStoreOutageConformanceTests<SqlServerJobsCoordinationFixture>(fixture);
