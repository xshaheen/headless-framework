// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

/// <summary>Runs the misfire-recovery conformance suite against SQL Server.</summary>
[Collection<SqlServerJobsClaimsCollection>]
public sealed class SqlServerRecoveryTests(SqlServerJobsCoordinationFixture fixture)
    : JobsRecoveryConformanceTests<SqlServerJobsCoordinationFixture>(fixture);
