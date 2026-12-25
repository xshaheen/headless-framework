// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

/// <summary>Runs the retry delay conformance suite against SqlServer.</summary>
[Collection<SqlServerJobsCoordinationFixture>]
public sealed class SqlServerRetryDelayTests(SqlServerJobsCoordinationFixture fixture)
    : JobsRetryDelayConformanceTests<SqlServerJobsCoordinationFixture>(fixture)
{
    protected override string CopyStatement(string schema, string table) => $"""
        UPDATE [{schema}].[{table}]
        SET RetryDelays = (
            SELECT '[' + ISNULL(STRING_AGG(CONVERT(nvarchar(max), CONCAT(
                '"', s.seconds / 86400, '.', CONVERT(char(8), DATEADD(second, s.seconds % 86400, 0), 108), '"')), ',')
                WITHIN GROUP (ORDER BY s.position), '') + ']'
            FROM (
                SELECT CONVERT(int, [key]) AS position, IIF(CONVERT(int, [value]) > 0, CONVERT(int, [value]), 0) AS seconds
                FROM OPENJSON(RetryIntervals)) AS s)
        WHERE RetryIntervals IS NOT NULL;
        """;
}
