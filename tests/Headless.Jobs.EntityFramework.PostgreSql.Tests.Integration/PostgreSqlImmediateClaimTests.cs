// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data;
using Npgsql;

namespace Tests;

/// <summary>Runs the partial immediate-claim conformance suite against PostgreSQL.</summary>
[Collection<PostgreSqlJobsClaimsCollection>]
public sealed class PostgreSqlImmediateClaimTests(PostgreSqlJobsCoordinationFixture fixture)
    : JobsImmediateClaimConformanceTests<PostgreSqlJobsCoordinationFixture>(fixture)
{
    protected override string RejectNewClaimsSql(string table) =>
        $"ALTER TABLE {table} ADD CONSTRAINT ck_test_reject_claims CHECK (\"Status\" <> 'InProgress') NOT VALID;";

    protected override async Task DropClaimConnectionAsync(IDbCommand? nextGrant, CancellationToken cancellationToken)
    {
        await ExecuteSqlAsync(
            """
            SELECT pg_terminate_backend(pid, 10000) FROM pg_stat_activity
            WHERE datname = current_database() AND pid <> pg_backend_pid() AND backend_type = 'client backend';
            """,
            cancellationToken
        );
        // Idle pooled connections died with the claim's, and the next statement must not be handed one of them.
        NpgsqlConnection.ClearAllPools();
    }
}
