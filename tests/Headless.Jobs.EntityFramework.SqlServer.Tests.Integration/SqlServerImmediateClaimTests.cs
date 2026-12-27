// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data;

namespace Tests;

/// <summary>Runs the partial immediate-claim conformance suite against SQL Server.</summary>
[Collection<SqlServerJobsClaimsCollection>]
public sealed class SqlServerImmediateClaimTests(SqlServerJobsCoordinationFixture fixture)
    : JobsImmediateClaimConformanceTests<SqlServerJobsCoordinationFixture>(fixture)
{
    protected override string RejectNewClaimsSql(string table) =>
        $"ALTER TABLE {table} WITH NOCHECK ADD CONSTRAINT ck_test_reject_claims CHECK ([Status] <> 'InProgress');";

    protected override Task DropClaimConnectionAsync(IDbCommand? nextGrant, CancellationToken cancellationToken)
    {
        // SqlClient reconnects a connection killed while idle, so the session has to die inside the statement. A severity
        // 20 error ends it before the update that follows runs.
        nextGrant!.CommandText = "RAISERROR(N'test drops the connection', 20, 1) WITH LOG; " + nextGrant.CommandText;

        return Task.CompletedTask;
    }
}
