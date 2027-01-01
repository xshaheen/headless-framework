// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data;
using System.Data.Common;
using System.Globalization;
using Headless.Checks;
using Headless.Sql;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Headless.AuditLog.PostgreSql;

/// <summary>
/// Evaluates whether a PostgreSQL monthly-partitioned audit log table has every partition in its expected UTC horizon.
/// </summary>
internal static class PostgreSqlAuditLogPartitionHorizon
{
    internal const string ProbeFailedDescription = "The PostgreSQL audit log partition horizon check failed.";

    /// <summary>The first day of the UTC calendar month <paramref name="instant" /> falls in.</summary>
    public static DateOnly MonthOf(DateTimeOffset instant)
    {
        var utc = instant.UtcDateTime;

        return new DateOnly(utc.Year, utc.Month, 1);
    }

    /// <summary>
    /// The UTC months the latest daily partition upkeep run should have provisioned: the current month through
    /// <paramref name="monthsAhead" /> months past the month one day ago (giving a daily job a 24-hour grace window at
    /// month rollover without going degraded on the first of the month).
    /// </summary>
    public static IReadOnlyList<DateOnly> ExpectedMonths(DateTimeOffset now, int monthsAhead)
    {
        Argument.IsGreaterThanOrEqualTo(monthsAhead, 0);

        var utcNow = now.ToUniversalTime();
        var current = MonthOf(utcNow);
        var graceInstant =
            utcNow - DateTimeOffset.MinValue >= TimeSpan.FromDays(1)
                ? utcNow - TimeSpan.FromDays(1)
                : DateTimeOffset.MinValue;
        var graceMonth = MonthOf(graceInstant);
        var maxMonth = new DateOnly(9999, 12, 1);
        var maxAddableMonths = ((9999 - graceMonth.Year) * 12) + (12 - graceMonth.Month);
        var last = monthsAhead >= maxAddableMonths ? maxMonth : graceMonth.AddMonths(monthsAhead);

        return _Months(current, last < current ? current : last);
    }

    /// <summary>The UTC months an upkeep run at <paramref name="now"/> leaves a partition for.</summary>
    public static IReadOnlyList<DateOnly> EnsuredMonths(DateTimeOffset now, int monthsAhead)
    {
        Argument.IsGreaterThanOrEqualTo(monthsAhead, 0);

        var current = MonthOf(now);

        return _Months(current, current.AddMonths(monthsAhead));
    }

    private static List<DateOnly> _Months(DateOnly first, DateOnly last)
    {
        var months = new List<DateOnly>();
        var month = first;

        // The last month is checked before the step: nothing follows December 9999.
        while (true)
        {
            months.Add(month);

            if (month >= last)
            {
                break;
            }

            month = month.AddMonths(1);
        }

        return months;
    }

    /// <summary>Returns the PostgreSQL partition name matching <see cref="PostgreSqlAuditLogSql" /> for a UTC month.</summary>
    public static string PartitionName(string tableName, DateOnly month)
    {
        return string.Create(CultureInfo.InvariantCulture, $"{tableName}_{month:yyyy_MM}");
    }

    /// <summary>
    /// Checks the partition horizon over <paramref name="connection" /> and reports <see cref="HealthStatus.Healthy" />,
    /// <see cref="HealthStatus.Degraded" /> (future partitions missing, or current month missing with a DEFAULT
    /// partition), or <see cref="HealthStatus.Unhealthy" /> (current month missing with no DEFAULT partition).
    /// </summary>
    public static async Task<HealthCheckResult> CheckHealthAsync(
        DbConnection connection,
        ISqlDialect dialect,
        string schema,
        string tableName,
        int monthsAhead,
        DateTimeOffset now,
        int commandTimeoutSeconds,
        HealthStatus failureStatus,
        CancellationToken cancellationToken
    )
    {
        Argument.IsNotNull(connection);
        Argument.IsNotNull(dialect);
        Argument.IsNotNullOrWhiteSpace(schema);
        Argument.IsNotNullOrWhiteSpace(tableName);

        var months = ExpectedMonths(now, monthsAhead);
        var expectedNames = months.Select(m => PartitionName(tableName, m)).ToArray();

        var opened = false;

        if (connection.State != ConnectionState.Open)
        {
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
            opened = true;
        }

        try
        {
            var missing = await _ReadMissingPartitionsAsync(
                    connection,
                    dialect,
                    schema,
                    tableName,
                    expectedNames,
                    commandTimeoutSeconds,
                    cancellationToken
                )
                .ConfigureAwait(false);

            if (missing.Count == 0)
            {
                return HealthCheckResult.Healthy();
            }

            var data = new Dictionary<string, object>(StringComparer.Ordinal) { ["missing"] = missing };
            var currentPartition = expectedNames[0];

            if (!missing.Contains(currentPartition, StringComparer.Ordinal))
            {
                return HealthCheckResult.Degraded(
                    $"The audit log table {schema}.{tableName} is missing {missing.Count} future partition(s); no retention run has kept the horizon.",
                    data: data
                );
            }

            var hasDefault = await _HasDefaultPartitionAsync(
                    connection,
                    dialect,
                    schema,
                    tableName,
                    commandTimeoutSeconds,
                    cancellationToken
                )
                .ConfigureAwait(false);

            return hasDefault
                ? HealthCheckResult.Degraded(
                    $"The audit log table {schema}.{tableName} is missing partition '{currentPartition}' (writes are falling back to the DEFAULT partition).",
                    data: data
                )
                : new HealthCheckResult(
                    failureStatus,
                    $"The audit log table {schema}.{tableName} has no partition for the current month ({currentPartition}), so audit writes fail.",
                    data: data
                );
        }
        finally
        {
            if (opened)
            {
                await connection.CloseAsync().ConfigureAwait(false);
            }
        }
    }

    private static async Task<IReadOnlyList<string>> _ReadMissingPartitionsAsync(
        DbConnection connection,
        ISqlDialect dialect,
        string schema,
        string tableName,
        string[] expectedNames,
        int commandTimeoutSeconds,
        CancellationToken cancellationToken
    )
    {
        await using var command = connection.CreateCommand();
        command.CommandTimeout = commandTimeoutSeconds;
        command.CommandText = """
            SELECT t.n
            FROM unnest(@Names) WITH ORDINALITY AS t(n, i)
            WHERE NOT EXISTS (
                SELECT 1
                FROM pg_catalog.pg_inherits AS inh
                JOIN pg_catalog.pg_class AS c ON c.oid = inh.inhrelid
                JOIN pg_catalog.pg_namespace AS ns ON ns.oid = c.relnamespace
                WHERE inh.inhparent = pg_catalog.to_regclass(pg_catalog.format('%I.%I', @Schema, @Table))
                    AND ns.nspname = @Schema
                    AND c.relname = t.n
            )
            ORDER BY t.i;
            """;

        var namesParam = command.CreateParameter();
        namesParam.ParameterName = "Names";
        namesParam.Value = expectedNames;
        command.Parameters.Add(namesParam);

        dialect.AddParameter(command, "Schema", SqlColumnType.Text(-1), schema);
        dialect.AddParameter(command, "Table", SqlColumnType.Text(-1), tableName);

        var missing = new List<string>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);

        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            missing.Add(reader.GetString(0));
        }

        return missing;
    }

    private static async Task<bool> _HasDefaultPartitionAsync(
        DbConnection connection,
        ISqlDialect dialect,
        string schema,
        string tableName,
        int commandTimeoutSeconds,
        CancellationToken cancellationToken
    )
    {
        await using var command = connection.CreateCommand();
        command.CommandTimeout = commandTimeoutSeconds;
        command.CommandText = """
            SELECT p.partdefid <> 0
            FROM pg_catalog.pg_partitioned_table AS p
            WHERE p.partrelid = pg_catalog.to_regclass(pg_catalog.format('%I.%I', @Schema, @Table));
            """;
        dialect.AddParameter(command, "Schema", SqlColumnType.Text(-1), schema);
        dialect.AddParameter(command, "Table", SqlColumnType.Text(-1), tableName);

        var scalar = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);

        return scalar is true;
    }
}
