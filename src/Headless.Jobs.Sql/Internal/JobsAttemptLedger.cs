// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Jobs.Internal;

/// <summary>
/// The attempt-history writes, on a session its caller already enlisted in the transaction that moved the run.
/// </summary>
/// <remarks>
/// Every caller first writes the run row (the open stamps its change marker, a close ends or hands back the run), so the
/// run row's lock serializes every attempt write of one run: two writers can never both close one attempt or number two
/// attempts alike.
/// </remarks>
internal static class JobsAttemptLedger
{
    /// <summary>Inserts the run's next attempt, open, numbered one past its last.</summary>
    public static async Task OpenAsync(
        JobsSession session,
        JobAttemptsTable table,
        Guid runId,
        string ownerId,
        DateTimeOffset startedAt,
        CancellationToken cancellationToken
    )
    {
        await using var command = session.Command(
            $"""
            INSERT INTO {table.Sql} ({table.RunId}, {table.Number}, {table.OwnerId}, {table.StartedAt})
            SELECT @runId, COALESCE(MAX({table.Number}), 0) + 1, @ownerId, @startedAt
            FROM {table.Sql}
            WHERE {table.RunId} = @runId
            """
        );
        await command
            .Guid("runId", runId)
            .Text("ownerId", ownerId)
            .Instant("startedAt", startedAt)
            .ExecuteAsync(cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Closes the open attempt of each run in <paramref name="runs" /> with <paramref name="end" />; when
    /// <paramref name="insertWhenMissing" /> is set, a run with no open attempt gets one inserted closed, numbered one
    /// past its last, with the owner its caller knows.
    /// </summary>
    public static async Task CloseAsync(
        JobsSession session,
        JobAttemptsTable table,
        IReadOnlyCollection<(Guid RunId, string? OwnerId)> runs,
        JobAttemptEnd end,
        bool insertWhenMissing,
        CancellationToken cancellationToken
    )
    {
        if (runs.Count == 0)
        {
            return;
        }

        var ids = runs.Select(static run => run.RunId).Distinct().ToList();
        HashSet<Guid>? open = null;

        // Which runs had an open attempt matters only to insert for the others. One run needs no read for it: the
        // update's row count answers. Where it is read, that one read decides both which runs are closed and which get
        // an attempt inserted.
        if (insertWhenMissing && ids.Count > 1)
        {
            await using var query = session.Command(
                $"""
                SELECT DISTINCT {table.RunId}
                FROM {table.Sql}
                WHERE {session.Dialect.InList(table.RunId, "ids", Sql.SqlColumnType.Guid)} AND {table.EndedAt} IS NULL
                """
            );
            var found = await query
                .Ids("ids", ids)
                .ReadAsync(static reader => reader.GetGuid(0), cancellationToken)
                .ConfigureAwait(false);
            open = [.. found];
        }

        IReadOnlyCollection<Guid> closing = open is null ? ids : open;
        var closed = 0;

        if (closing.Count != 0)
        {
            await using var update = session.Command(
                $"""
                UPDATE {table.Sql}
                SET {table.EndedAt} = @endedAt, {table.Outcome} = @outcome,
                    {table.ExceptionMessage} = @message, {table.FailureFingerprint} = @fingerprint
                WHERE {session.Dialect.InList(table.RunId, "ids", Sql.SqlColumnType.Guid)} AND {table.EndedAt} IS NULL
                """
            );
            closed = await update
                .Ids("ids", closing)
                .Instant("endedAt", end.EndedAt)
                .Enum<JobAttemptOutcome>("outcome", end.Outcome)
                .Text("message", end.ExceptionMessage)
                .Text("fingerprint", end.FailureFingerprint)
                .ExecuteAsync(cancellationToken)
                .ConfigureAwait(false);
        }

        if (!insertWhenMissing || (ids.Count == 1 && closed != 0))
        {
            return;
        }

        foreach (var (runId, ownerId) in runs.DistinctBy(static run => run.RunId))
        {
            if (open?.Contains(runId) == true)
            {
                continue;
            }

            await using var insert = session.Command(
                $"""
                INSERT INTO {table.Sql} ({table.ColumnList})
                SELECT @runId, COALESCE(MAX({table.Number}), 0) + 1, @ownerId, @startedAt, @endedAt, @outcome,
                    @message, @fingerprint
                FROM {table.Sql}
                WHERE {table.RunId} = @runId
                """
            );
            await insert
                .Guid("runId", runId)
                .Text("ownerId", ownerId)
                .Instant("startedAt", end.StartedAt)
                .Instant("endedAt", end.EndedAt)
                .Enum<JobAttemptOutcome>("outcome", end.Outcome)
                .Text("message", end.ExceptionMessage)
                .Text("fingerprint", end.FailureFingerprint)
                .ExecuteAsync(cancellationToken)
                .ConfigureAwait(false);
        }
    }

    /// <summary>Returns the run's attempts in attempt order.</summary>
    public static async Task<IReadOnlyList<TAttempt>> ReadAsync<TAttempt>(
        JobsSession session,
        JobAttemptsTable table,
        Guid runId,
        CancellationToken cancellationToken
    )
        where TAttempt : JobAttemptEntity, new()
    {
        await using var command = session.Command(
            $"SELECT {table.ColumnList} FROM {table.Sql} WHERE {table.RunId} = @runId ORDER BY {table.Number}"
        );

        return await command
            .Guid("runId", runId)
            .ReadAsync(JobsRows.Attempt<TAttempt>, cancellationToken)
            .ConfigureAwait(false);
    }
}
