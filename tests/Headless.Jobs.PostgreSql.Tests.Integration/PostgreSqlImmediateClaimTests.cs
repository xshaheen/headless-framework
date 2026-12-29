// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data;

namespace Tests;

/// <summary>Runs the partial immediate-claim conformance suite against PostgreSQL.</summary>
[Collection<PostgreSqlJobsClaimsCollection>]
public sealed class PostgreSqlImmediateClaimTests(PostgreSqlJobsCoordinationFixture fixture)
    : JobsImmediateClaimConformanceTests<PostgreSqlJobsCoordinationFixture>(fixture)
{
    private const string _DropOnce = "headless.jobs_test_drop_once";
    private bool _armed;

    protected override string RejectNewClaimsSql(string table) =>
        $"ALTER TABLE {table} ADD CONSTRAINT ck_test_reject_claims CHECK (\"Status\" <>'InProgress') NOT VALID;";

    // Npgsql publishes no event before a command is sent, so the server ends the next updating session itself. The
    // sequence survives the rollback, which keeps the statements after it working.
    protected override async Task DropClaimConnectionAsync(IDbCommand? nextGrant, CancellationToken cancellationToken)
    {
        _armed = true;

        await ExecuteSqlAsync(
            $"""
            DROP SEQUENCE IF EXISTS {_DropOnce};
            CREATE SEQUENCE {_DropOnce};
            CREATE OR REPLACE FUNCTION {_DropOnce}() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN
                IF nextval('{_DropOnce}') = 1 THEN
                    PERFORM pg_terminate_backend(pg_backend_pid());
                END IF;
                RETURN NULL;
            END $$;
            CREATE OR REPLACE TRIGGER jobs_test_drop_once BEFORE UPDATE ON {Fixture.QualifiedTimeJobsTable}
                FOR EACH STATEMENT EXECUTE FUNCTION {_DropOnce}();
            """,
            cancellationToken
        );
    }

    protected override async ValueTask DisposeAsyncCore()
    {
        if (_armed)
        {
            await ExecuteSqlAsync(
                $"""
                DROP TRIGGER IF EXISTS jobs_test_drop_once ON {Fixture.QualifiedTimeJobsTable};
                DROP FUNCTION IF EXISTS {_DropOnce}();
                DROP SEQUENCE IF EXISTS {_DropOnce};
                """,
                CancellationToken.None
            );
        }

        await base.DisposeAsyncCore();
    }
}
