// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

/// <summary>Runs the failure-fingerprint conformance suite against PostgreSql.</summary>
[Collection<PostgreSqlJobsCoordinationFixture>]
public sealed class PostgreSqlFailureFingerprintTests(PostgreSqlJobsCoordinationFixture fixture)
    : JobsFailureFingerprintConformanceTests<PostgreSqlJobsCoordinationFixture>(fixture);
