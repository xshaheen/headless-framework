// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Microsoft.Data.SqlClient;

namespace Tests;

/// <summary>Runs the claim-retry conformance suite on SQL Server, with a genuine deadlock-victim exception.</summary>
[Collection<SqlServerJobsClaimsCollection>]
public sealed class SqlServerClaimRetryConformanceTests(SqlServerJobsCoordinationFixture fixture)
    : JobsClaimRetryConformanceTests<SqlServerJobsCoordinationFixture>(fixture)
{
    private const int _DeadlockVictimErrorNumber = 1205;

    protected override Exception CreateTransientClaimFailure() => SqlDeadlockVictim.CreateException();

    protected override bool IsInjectedFailure(Exception exception) =>
        exception is SqlException { Number: _DeadlockVictimErrorNumber };
}
