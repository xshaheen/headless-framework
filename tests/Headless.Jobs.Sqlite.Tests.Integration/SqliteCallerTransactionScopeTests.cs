// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

/// <summary>Runs the caller-transaction-scope conformance suite against SQLite.</summary>
[Collection<SqliteJobsCoordinationFixture>]
public sealed class SqliteCallerTransactionScopeTests(SqliteJobsCoordinationFixture fixture)
    : JobsCallerTransactionScopeConformanceTests<SqliteJobsCoordinationFixture>(fixture);
