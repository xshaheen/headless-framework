// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

/// <summary>Runs the failure-fingerprint conformance suite against SQLite.</summary>
[Collection<SqliteJobsCoordinationFixture>]
public sealed class SqliteFailureFingerprintTests(SqliteJobsCoordinationFixture fixture)
    : JobsFailureFingerprintConformanceTests<SqliteJobsCoordinationFixture>(fixture);
