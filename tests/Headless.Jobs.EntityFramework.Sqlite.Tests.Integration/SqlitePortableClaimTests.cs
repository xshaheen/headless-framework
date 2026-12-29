// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

/// <summary>Runs the portable-claim abort hygiene conformance suite against SQLite.</summary>
[Collection<SqliteJobsCoordinationFixture>]
public sealed class SqlitePortableClaimTests(SqliteJobsCoordinationFixture fixture)
    : JobsPortableClaimConformanceTests<SqliteJobsCoordinationFixture>(fixture);
