// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Jobs.Internal;

/// <summary>Renders the columns an execution state writes onto its row.</summary>
internal static class JobsExecutionWrites
{
    public static JobsRowSet CronOccurrence(
        JobsRelationalTables tables,
        JobExecutionState state,
        DateTimeOffset? sqliteStoreNow = null
    )
    {
        var table = tables.CronJobOccurrences;
        var set = JobsRowSet.For(tables, table);
        var boundSqliteNow = tables.IsSqlite ? sqliteStoreNow : null;
        var changed = state.PropertiesToUpdate;

        if (changed.Contains(nameof(JobExecutionState.Status)))
        {
            set.Value(table.Status, (command, name) => command.Enum(name, state.Status));

            if (state.Status == JobStatus.Skipped)
            {
                // A user-code skip is the occurrence's own verdict on its instant: it ran and chose not to act. Nothing
                // is owed, so the row accounts for the instant.
                set.Value(table.SkippedReason, (command, name) => command.Text(name, state.ExceptionDetails))
                    .Value(table.Disposition, (command, name) =>
                        command.Enum(name, CronOccurrenceDisposition.Accounted)
                    );
            }
        }

        _Common(
            set,
            state,
            new(
                table.ExecutedAt,
                table.ExceptionMessage,
                table.FailureFingerprint,
                table.ElapsedMilliseconds,
                table.RetryCount,
                table.ProgressPercent,
                table.ProgressMessage,
                table.ProgressUpdatedAt
            ),
            boundSqliteNow
        );

        if (changed.Contains(nameof(JobExecutionState.ScheduledAt)))
        {
            set.Value(table.ScheduledAt, (command, name) => command.Instant(name, state.ScheduledAt));
        }

        // Every write stamps UpdatedAt from the store clock; an occurrence's UpdatedAt otherwise freezes at its last
        // claim for the whole run.
        if (boundSqliteNow is { } updatedAt)
        {
            set.Value(table.UpdatedAt, (command, name) => command.Instant(name, updatedAt));
        }
        else
        {
            set.Now(table.UpdatedAt);
        }

        return set;
    }

    /// <param name="tables">The job store's tables.</param>
    /// <param name="state">The execution state to write.</param>
    /// <param name="sqliteStoreNow">The host clock that keeps SQLite's workflow timestamps in one clock domain.</param>
    public static JobsRowSet TimeJob(
        JobsRelationalTables tables,
        JobExecutionState state,
        DateTimeOffset? sqliteStoreNow = null
    )
    {
        var table = tables.TimeJobs;
        var set = JobsRowSet.For(tables, table);
        var boundSqliteNow = tables.IsSqlite ? sqliteStoreNow : null;
        var changed = state.PropertiesToUpdate;

        if (changed.Contains(nameof(JobExecutionState.Status)))
        {
            set.Value(table.Status, (command, name) => command.Enum(name, state.Status));

            if (state.Status == JobStatus.InProgress)
            {
                set.Now(table.AttemptStartedAt);
            }
            else if (ChainRunConditionRules.IsTerminal(state.Status) || state.Status == JobStatus.Idle)
            {
                set.Null(table.AttemptStartedAt);
            }

            if (state.Status == JobStatus.Skipped)
            {
                set.Value(table.SkippedReason, (command, name) => command.Text(name, state.ExceptionDetails));
            }

            if (
                changed.Contains(nameof(JobExecutionState.SelectedDecisionPath))
                && state.Status is JobStatus.Succeeded or JobStatus.DueDone
            )
            {
                set.Value(table.SelectedDecisionPath, (command, name) =>
                    command.Text(name, state.SelectedDecisionPath)
                );
            }
        }
        else if (state.ResetAttemptStartedAt)
        {
            set.Now(table.AttemptStartedAt);
        }

        _Common(
            set,
            state,
            new(
                table.ExecutedAt,
                table.ExceptionMessage,
                table.FailureFingerprint,
                table.ElapsedMilliseconds,
                table.RetryCount,
                table.ProgressPercent,
                table.ProgressMessage,
                table.ProgressUpdatedAt
            ),
            boundSqliteNow
        );

        // UpdatedAt comes from the database clock, not a bound app-clock value, so the column stays monotonic per row
        // whichever node writes it.
        if (boundSqliteNow is { } updatedAt)
        {
            set.Value(table.UpdatedAt, (command, name) => command.Instant(name, updatedAt));
        }
        else
        {
            set.Now(table.UpdatedAt);
        }

        return set;
    }

    private static void _Common(
        JobsRowSet set,
        JobExecutionState state,
        SharedColumns columns,
        DateTimeOffset? boundSqliteNow
    )
    {
        var changed = state.PropertiesToUpdate;

        if (
            changed.Contains(nameof(JobExecutionState.ExecutedAt))
            || (changed.Contains(nameof(JobExecutionState.Status)) && ChainRunConditionRules.IsTerminal(state.Status))
        )
        {
            // Terminal completion is stamped by the store clock, so worker clock skew cannot shift workflow wait
            // deadlines or terminal timestamps.
            if (boundSqliteNow is { } executedAt)
            {
                set.Value(columns.ExecutedAt, (command, name) => command.Instant(name, executedAt));
            }
            else
            {
                set.Now(columns.ExecutedAt);
            }
        }

        if (changed.Contains(nameof(JobExecutionState.ExceptionDetails)) && state.Status != JobStatus.Skipped)
        {
            set.Value(columns.ExceptionMessage, (command, name) => command.Text(name, state.ExceptionDetails));
        }

        if (changed.Contains(nameof(JobExecutionState.FailureFingerprint)))
        {
            set.Value(columns.FailureFingerprint, (command, name) => command.Text(name, state.FailureFingerprint));
        }

        if (changed.Contains(nameof(JobExecutionState.ElapsedMilliseconds)))
        {
            set.Value(columns.ElapsedMilliseconds, (command, name) => command.Int64(name, state.ElapsedMilliseconds));
        }

        if (changed.Contains(nameof(JobExecutionState.RetryCount)))
        {
            set.Value(columns.RetryCount, (command, name) => command.Int32(name, state.RetryCount));
        }

        // The report the throttle had not written yet when the run ended, stamped with the database clock.
        if (changed.Contains(nameof(JobExecutionState.Progress)) && state.Progress is { } progress)
        {
            set.Value(columns.ProgressPercent, (command, name) => command.Double(name, progress.Percent))
                .Value(columns.ProgressMessage, (command, name) => command.Text(name, progress.Message))
                .Now(columns.ProgressUpdatedAt);
        }
    }

    // The columns a time job and a cron occurrence share.
    private sealed record SharedColumns(
        string ExecutedAt,
        string ExceptionMessage,
        string FailureFingerprint,
        string ElapsedMilliseconds,
        string RetryCount,
        string ProgressPercent,
        string ProgressMessage,
        string ProgressUpdatedAt
    );
}
