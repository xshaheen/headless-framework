// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Globalization;
using Headless.Sql;

namespace Headless.Jobs.Internal;

/// <summary>
/// Inserts one cron occurrence only when its instant is free, without ever raising a duplicate-key error: a losing
/// writer inserts nothing, so the transaction around it stays usable.
/// </summary>
internal static class JobsCronOccurrenceInsert
{
    /// <summary>Inserts <paramref name="occurrence" /> and returns whether it went in.</summary>
    /// <param name="session">The session; SQL Server needs a transaction on it to lock the instant.</param>
    /// <param name="occurrence">The row to write.</param>
    /// <param name="rejectAccountedInstant">
    /// Whether any row that accounts for the instant keeps the insert out, finished rows included. Otherwise only a
    /// live row does, and only against another live row.
    /// </param>
    /// <param name="stampDatabaseTimes">Whether the database clock stamps the creation and update instants.</param>
    /// <param name="cancellationToken">The token to observe.</param>
    public static async Task<bool> TryInsertAsync(
        JobsSession session,
        CronJobOccurrenceEntity occurrence,
        bool rejectAccountedInstant,
        bool stampDatabaseTimes,
        CancellationToken cancellationToken
    )
    {
        var tables = session.Tables;
        var table = tables.CronJobOccurrences;
        var parameters = new List<Action<JobsCommand>>();
        var values = new List<string>();

        _Add((command, name) => command.Guid(name, occurrence.Id));
        _Add((command, name) => command.Text(name, occurrence.Function));
        _Add((command, name) => command.Text(name, occurrence.ContractVersion));
        _Add((command, name) => command.Binary(name, occurrence.Request));
        _Add((command, name) => command.Text(name, occurrence.CorrelationId));
        _Add((command, name) => command.Text(name, occurrence.CausationId));
        _Add((command, name) => command.Text(name, occurrence.TenantId));
        _Add((command, name) => command.Text(name, occurrence.Culture));
        _Add((command, name) => command.Text(name, occurrence.UICulture));
        _Add((command, name) => command.Text(name, occurrence.TraceParent));
        _Add((command, name) => command.Enum(name, occurrence.Status));
        _Add((command, name) => command.Int64(name, occurrence.Lease.Generation));
        _Add((command, name) => command.Set(name, SqlColumnType.Int16, (short)occurrence.Lease.State));
        _Add((command, name) => command.Instant(name, occurrence.Lease.ExpiresAt));
        _Add((command, name) => command.Text(name, occurrence.Lease.Holder));
        _Add((command, name) => command.Int32(name, occurrence.Lease.TakeoverCount));
        _Add((command, name) => command.Instant(name, occurrence.ScheduledAt));
        _Add((command, name) => command.Guid(name, occurrence.CronJobId));
        _Add((command, name) => command.Instant(name, occurrence.ExecutedAt));
        _Add((command, name) => command.Enum(name, occurrence.OnNodeDeath));
        _Add((command, name) => command.Text(name, occurrence.ExceptionMessage));
        _Add((command, name) => command.Text(name, occurrence.FailureFingerprint));
        _Add((command, name) => command.Text(name, occurrence.SkippedReason));
        _Add((command, name) => command.Enum(name, occurrence.Disposition));
        _Add((command, name) => command.Int64(name, occurrence.ElapsedMilliseconds));
        _Add((command, name) => command.Double(name, occurrence.ProgressPercent));
        _Add((command, name) => command.Text(name, occurrence.ProgressMessage));
        _Add((command, name) => command.Instant(name, occurrence.ProgressUpdatedAt));
        _Add((command, name) => command.Int32(name, occurrence.RetryCount));
        _Add((command, name) => command.Instant(name, occurrence.RecoveredFrom));

        if (stampDatabaseTimes)
        {
            values.Add(SqlDialectTokens.Now);
            values.Add(SqlDialectTokens.Now);
        }
        else
        {
            _Add((command, name) => command.Instant(name, occurrence.CreatedAt));
            _Add((command, name) => command.Instant(name, occurrence.UpdatedAt));
        }

        // The change marker is the database clock on every engine.
        values.Add(SqlDialectTokens.Now);
        _Add((command, name) => command.Guid(name, occurrence.WorkflowInstanceId));
        _Add((command, name) => command.Bool(name, occurrence.IsWorkflowOccurrence));

        // Only a live row occupies an instant, so a finished row may be written beside one.
        var taken =
            rejectAccountedInstant
                ? $"NOT ({table.Status} = {JobsEnumText<JobStatus>.Literal(CronOccurrenceAccounting.UnaccountedStatus)} AND {table.Disposition} = {JobsEnumText<CronOccurrenceDisposition>.Literal(CronOccurrenceAccounting.UnaccountedDisposition)})"
            : CronOverlapRule.IsUnfinished(occurrence.Status)
                ? $"{table.Status} IN ({JobsEnumText<JobStatus>.Literal(JobStatus.Idle)}, {JobsEnumText<JobStatus>.Literal(JobStatus.Queued)}, {JobsEnumText<JobStatus>.Literal(JobStatus.InProgress)})"
            : null;
        var instant = taken is null
            ? "1 = 0"
            : $"{table.CronJobId} = @JobsInstantCronJobId AND {table.ScheduledAt} = @JobsInstantScheduledAt AND {taken}";
        var select = string.Join(", ", values);

        // SQL Server has no conflict clause, so writers of one instant take turns on a key lock and then check it. The
        // others absorb a concurrent winner's row through the unique index on live instants.
        if (tables.IsSqlServer && taken is not null)
        {
            await JobsKeyLock
                .AcquireCronInstantAsync(session, occurrence.CronJobId, occurrence.ScheduledAt, cancellationToken)
                .ConfigureAwait(false);
        }

        // Without a guard nothing is read, and the engine cannot plan a seek for a predicate that is never true.
        var lockHint = taken is null ? string.Empty : " WITH (UPDLOCK, ROWLOCK, REPEATABLEREAD, FORCESEEK)";

        var sql = tables.IsSqlServer
            ? $"""
                INSERT INTO {table.Sql} ({table.ColumnList})
                OUTPUT inserted.{table.Id}
                SELECT {select}
                WHERE NOT EXISTS (SELECT 1 FROM {table.Sql}{lockHint} WHERE {instant})
                """
            : $"""
                INSERT INTO {table.Sql} ({table.ColumnList})
                SELECT {select}
                WHERE NOT EXISTS (SELECT 1 FROM {table.Sql} WHERE {instant})
                ON CONFLICT DO NOTHING
                RETURNING {table.Id}
                """;

        await using var command = session.Command(sql);

        foreach (var bind in parameters)
        {
            bind(command);
        }

        if (taken is not null)
        {
            command
                .Guid("JobsInstantCronJobId", occurrence.CronJobId)
                .Instant("JobsInstantScheduledAt", occurrence.ScheduledAt);
        }

        return await command.AnyAsync(cancellationToken).ConfigureAwait(false);

        void _Add(Action<JobsCommand, string> bind)
        {
            var name = string.Create(CultureInfo.InvariantCulture, $"JobsInsert{values.Count}");
            values.Add("@" + name);
            parameters.Add(command => bind(command, name));
        }
    }
}
