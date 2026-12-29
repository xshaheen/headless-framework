// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Sql;

namespace Headless.Jobs.Internal;

/// <summary>
/// The instance lock, state transition, and event append every workflow state change is made of. The instance lock is
/// taken before any lock on the instance's members, so two transitions of one workflow cannot deadlock each other.
/// </summary>
internal static class JobsWorkflowStore
{
    public static async Task<LockedWorkflowInstance?> LockInstanceAsync(
        this JobsSession session,
        Guid workflowId,
        CancellationToken cancellationToken
    )
    {
        var table = session.Tables.WorkflowInstances;
        // HOLDLOCK keeps the range too, so an instance that does not exist yet cannot appear behind the lock.
        var hint = session.Tables.IsSqlServer ? " WITH (UPDLOCK, HOLDLOCK, ROWLOCK)" : string.Empty;
        var lockClause = session.Tables.IsPostgreSql ? " FOR UPDATE" : string.Empty;

        await using var command = session.Command(
            $"SELECT {table.Status}, {table.TenantId}, {table.RootFunction}, {table.Revision}, {table.EndReason}, "
                + $"{table.CurrentCompensationRound}, {table.CorrelationId}, {table.RetentionSeconds}, "
                + $"{table.PurgeAfter}, {table.DeadlineAt} "
                + $"FROM {table.Sql}{hint} WHERE {table.Id} = @id{lockClause}"
        );
        command.Guid("id", workflowId);

        return await command
            .ReadFirstAsync(
                reader =>
                {
                    var row = new JobsRowReader(reader);

                    return new LockedWorkflowInstance(
                        workflowId,
                        Status: row.Enum<JobWorkflowStatus>(),
                        TenantId: row.NullableString(),
                        RootFunction: row.String(),
                        Revision: row.Int64(),
                        EndReason: row.NullableEnum<JobWorkflowEndReason>(),
                        CurrentCompensationRound: row.Int32(),
                        CorrelationId: row.NullableString(),
                        RetentionSeconds: row.NullableInt32(),
                        PurgeAfter: row.NullableInstant(),
                        DeadlineAt: row.NullableInstant()
                    );
                },
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    /// <summary>Moves a locked instance out of <paramref name="expectedStatus" /> into its next state.</summary>
    /// <param name="session">The transaction holding the instance lock.</param>
    /// <param name="workflowId">The instance.</param>
    /// <param name="expectedStatus">The status the instance must still have.</param>
    /// <param name="newStatus">The status to store.</param>
    /// <param name="endReason">The end reason to store.</param>
    /// <param name="currentRound">The compensation round to store.</param>
    /// <param name="nextRevision">The revision to store.</param>
    /// <param name="finalize">Whether to stamp the completion time and start the retention period.</param>
    /// <param name="storeNow">The store's clock, used where the engine cannot stamp it in the statement.</param>
    /// <param name="cancellationToken">Cancels the statement.</param>
    /// <param name="clearFinalStamps">Whether to remove the completion time and retention deadline.</param>
    /// <param name="expectedRevision">The revision the instance must still have, when the caller saw one.</param>
    /// <returns><see langword="false" /> when the instance no longer matched and nothing changed.</returns>
    public static async Task<bool> UpdateInstanceStateAsync(
        this JobsSession session,
        Guid workflowId,
        JobWorkflowStatus expectedStatus,
        JobWorkflowStatus newStatus,
        JobWorkflowEndReason? endReason,
        int currentRound,
        long nextRevision,
        bool finalize,
        DateTimeOffset storeNow,
        CancellationToken cancellationToken,
        bool clearFinalStamps = false,
        long? expectedRevision = null
    )
    {
        var table = session.Tables.WorkflowInstances;
        var dialect = session.Dialect;
        var finalStamps = string.Empty;

        if (finalize)
        {
            var now = session.Tables.IsSqlite ? "@now" : SqlDialectTokens.Now;
            finalStamps =
                $"{table.CompletedAt} = {now}, {table.PurgeAfter} = CASE WHEN {table.RetentionSeconds} IS NULL "
                + $"THEN NULL ELSE {dialect.ShiftBySeconds(now, table.RetentionSeconds)} END, ";
        }
        else if (clearFinalStamps)
        {
            finalStamps = $"{table.CompletedAt} = NULL, {table.PurgeAfter} = NULL, ";
        }

        var revisionFilter = expectedRevision.HasValue ? $" AND {table.Revision} = @expectedRevision" : string.Empty;

        await using var command = session.Command(
            $"UPDATE {table.Sql} SET {table.Status} = @status, {table.EndReason} = @endReason, "
                + $"{table.CurrentCompensationRound} = @round, {table.Revision} = @revision, {finalStamps}"
                + $"{table.ChangedAt} = {dialect.NextChangeMarker(table.ChangedAt)} "
                + $"WHERE {table.Id} = @id AND {table.Status} = @expectedStatus{revisionFilter}"
        );
        command
            .Guid("id", workflowId)
            .Enum("status", newStatus)
            .Enum("endReason", endReason)
            .Enum("expectedStatus", expectedStatus)
            .Int32("round", currentRound)
            .Int64("revision", nextRevision);

        if (finalize && session.Tables.IsSqlite)
        {
            command.Instant("now", storeNow);
        }

        if (expectedRevision is { } revision)
        {
            command.Int64("expectedRevision", revision);
        }

        return await command.ExecuteAsync(cancellationToken).ConfigureAwait(false) == 1;
    }

    /// <summary>Records one transition of a workflow, under the revision that transition gave it.</summary>
    public static async Task AppendEventAsync(
        this JobsSession session,
        JobWorkflowEventEntity @event,
        CancellationToken cancellationToken
    )
    {
        var table = session.Tables.WorkflowEvents;
        var diagnostics = @event.Diagnostics is { Length: > JobWorkflowEventEntity.DiagnosticsMaxLength } text
            ? text[..JobWorkflowEventEntity.DiagnosticsMaxLength]
            : @event.Diagnostics;

        await using var command = session.Command(
            $"INSERT INTO {table.Sql} ({table.ColumnList}) VALUES (@workflowId, @revision, @kind, @status, "
                + "@endReason, @round, @targetJobId, @actor, @reason, @diagnostics, @occurredAt)"
        );
        command
            .Guid("workflowId", @event.WorkflowId)
            .Int64("revision", @event.Revision)
            .Enum("kind", @event.Kind)
            .Enum("status", @event.Status)
            .Enum("endReason", @event.EndReason)
            .Int32("round", @event.CompensationRound)
            .Guid("targetJobId", @event.TargetJobId)
            .Text("actor", @event.Actor)
            .Text("reason", @event.Reason)
            .Text("diagnostics", diagnostics)
            .Instant("occurredAt", @event.OccurredAt);

        await command.ExecuteAsync(cancellationToken).ConfigureAwait(false);
    }
}
