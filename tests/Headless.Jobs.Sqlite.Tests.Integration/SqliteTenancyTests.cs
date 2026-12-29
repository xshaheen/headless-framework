// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

/// <summary>Runs the tenancy conformance suite against SQLite.</summary>
[Collection<SqliteJobsCoordinationFixture>]
public sealed class SqliteTenancyTests(SqliteJobsCoordinationFixture fixture)
    : JobsTenancyConformanceTests<SqliteJobsCoordinationFixture>(fixture);
