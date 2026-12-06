// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

/// <summary>Runs the failure-fingerprint conformance suite against SQL Server.</summary>
[Collection<SqlServerJobsCoordinationFixture>]
public sealed class SqlServerFailureFingerprintTests(SqlServerJobsCoordinationFixture fixture)
    : JobsFailureFingerprintConformanceTests<SqlServerJobsCoordinationFixture>(fixture);
