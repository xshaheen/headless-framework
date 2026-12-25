// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

/// <summary>Runs the retry delay conformance suite against PostgreSql.</summary>
[Collection<PostgreSqlJobsCoordinationFixture>]
public sealed class PostgreSqlRetryDelayTests(PostgreSqlJobsCoordinationFixture fixture)
    : JobsRetryDelayConformanceTests<PostgreSqlJobsCoordinationFixture>(fixture)
{
    protected override string CopyStatement(string schema, string table) => $"""
        UPDATE {schema}.{table}
        SET retry_delays = ARRAY(
            SELECT make_interval(secs => GREATEST(s.seconds, 0))
            FROM unnest(retry_intervals) WITH ORDINALITY AS s (seconds, position)
            ORDER BY s.position)
        WHERE retry_intervals IS NOT NULL;
        """;
}
