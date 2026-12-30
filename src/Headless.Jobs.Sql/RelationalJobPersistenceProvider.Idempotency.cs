// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.Jobs.Internal;
using Headless.Sql;
using Headless.UnitOfWork;

namespace Headless.Jobs;

/// <summary>
/// Idempotent enqueue: a transaction-owned lock on the reservation identity, the database's statement clock for expiry,
/// and insert-or-observe inside one transaction.
/// </summary>
internal sealed partial class RelationalJobPersistenceProvider
{
    // Large enough that a steady stream of unique keys drains in a few statements per interval, small enough that one
    // statement's locks and log volume stay short.
    private const int _IdempotencySweepBatchSize = 1000;

    // Bounds one pass, so a backlog cannot hold back the sweeps that run after it. The next pass goes on from there.
    private const int _IdempotencySweepMaxBatches = 100;

    public async Task<JobIdempotencyEnqueueResult> AddIdempotentTimeJobAsync(
        TimeJobEntity job,
        string idempotencyKey,
        TimeSpan idempotencyTtl,
        TimeJobDueTimeSeeder? seeder,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(job);
        Argument.IsNotEmpty(idempotencyKey);
        JobIntentFingerprint.RejectOrdinaryMutation(job);
        _RejectCallerWorkflowMetadata(job);
        JobContract.ValidateName(idempotencyKey);
        JobContract.ValidateIdempotencyTtl(idempotencyTtl);

        var (result, persisted) = await _runner
            .TransactionAsync(
                "jobs.enqueue-idempotent",
                async (session, ct) =>
                {
                    // Clone so a rolled-back attempt never leaves durable stamps on the caller's entity.
                    var candidate = job.Clone();
                    var outcome = await _IdempotencyEnqueueAsync(
                            session,
                            candidate,
                            idempotencyKey,
                            idempotencyTtl,
                            seeder,
                            ct
                        )
                        .ConfigureAwait(false);

                    return (outcome, candidate);
                },
                cancellationToken
            )
            .ConfigureAwait(false);

        _CopyPersistedIdempotentState(job, persisted, result);

        return result;
    }

    // A hit replaces the pre-stamped id with the reservation's job id; a creation also carries back what the store
    // resolved for the chain it wrote.
    private static void _CopyPersistedIdempotentState(
        TimeJobEntity target,
        TimeJobEntity persisted,
        JobIdempotencyEnqueueResult result
    )
    {
        target.Id = result.JobId;

        if (result.Created)
        {
            target.ScheduledAt = persisted.ScheduledAt;
            target.CopyPersistedChildrenFrom(persisted);
        }
    }

    public async Task<Guid?> FindIdempotentTimeJobIdAsync(
        TimeJobEntity job,
        string idempotencyKey,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(job);

        return await _runner
            .ReadAsync(
                "jobs.find-idempotent",
                (session, ct) => _FindIdempotentJobIdAsync(session, job, idempotencyKey, ct),
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    public Task<Guid?> ReadIdempotentTimeJobIdAsync(
        TimeJobEntity job,
        string idempotencyKey,
        IRelationalUnitOfWorkResource relationalResource,
        CancellationToken cancellationToken = default
    )
    {
        ValidateContext(relationalResource, CoordinatedContextValidation.Idempotency);
        var session = _runner.Session(relationalResource.Connection, relationalResource.Transaction);

        return _FindIdempotentJobIdAsync(session, job, idempotencyKey, cancellationToken);
    }

    private async Task<Guid?> _FindIdempotentJobIdAsync(
        JobsSession session,
        TimeJobEntity job,
        string idempotencyKey,
        CancellationToken cancellationToken
    )
    {
        var table = Tables.IdempotencyReservations;
        await using var command = session.Command(
            $"SELECT {table.ColumnList} FROM {table.Sql} WHERE {table.ScopeKey} = @scopeKey "
                + $"AND {table.Function} = @function AND {table.ContractVersion} = @contractVersion "
                + $"AND {table.IdempotencyKey} = @idempotencyKey"
        );
        var reservation = await command
            .Text("scopeKey", JobContract.CanonicalScopeKey(job.TenantId), JobsColumnLengths.Name)
            .Text("function", job.Function, JobsColumnLengths.Name)
            .Text("contractVersion", job.ContractVersion, JobsColumnLengths.Version)
            .Text("idempotencyKey", idempotencyKey, JobsColumnLengths.Name)
            .ReadFirstAsync(JobsRows.IdempotencyReservation, cancellationToken)
            .ConfigureAwait(false);

        return
            reservation is not null
            && reservation.ExpiresAt > await _StoreNowAsync(session, cancellationToken).ConfigureAwait(false)
            ? reservation.JobId
            : null;
    }

    public async Task<int> DeleteExpiredIdempotencyReservationsAsync(CancellationToken cancellationToken = default)
    {
        // An engine without idempotent enqueue has never taken a reservation.
        if (!storage.Provider.SupportsKeyedAndIdempotency)
        {
            return 0;
        }

        var sql = _DeleteExpiredReservationsSql();
        var total = 0;

        for (var batch = 0; batch < _IdempotencySweepMaxBatches; batch++)
        {
            // Each batch commits alone, so none holds its row locks past its own delete. An enqueue that replaces an
            // expired row deletes it itself, so losing that race to it is harmless either way.
            var deleted = await _runner
                .StatementAsync(
                    "jobs.sweep-idempotency-reservations",
                    async (session, ct) =>
                    {
                        await using var command = session.Command(sql);

                        return await command
                            .Int32("batchSize", _IdempotencySweepBatchSize)
                            .ExecuteAsync(ct)
                            .ConfigureAwait(false);
                    },
                    cancellationToken
                )
                .ConfigureAwait(false);

            // A short batch is not the last one: a locked row counts toward the batch and is then skipped.
            if (deleted == 0)
            {
                break;
            }

            total += deleted;
        }

        return total;
    }

    private string _DeleteExpiredReservationsSql()
    {
        var table = Tables.IdempotencyReservations;
        string[] key = [table.ScopeKey, table.Function, table.ContractVersion, table.IdempotencyKey];
        var expired = $"{table.ExpiresAt} <= {SqlDialectTokens.Now}";

        if (!Tables.IsSqlServer)
        {
            return Dialect.Render(new SqlDeleteBatch(table.Sql, key, expired, "batchSize") { Seek = true });
        }

        // An enqueue that replaces an expired reservation locks the row and then its expiry index entry. A delete that
        // found the row through that index and waited for it would deadlock with the enqueue. The index holds every key
        // column, so its search never reads the row: the join back does, and its hint is the one that skips. LOOP keeps
        // the index search first.
        const string hint = "WITH (FORCESEEK, READPAST, ROWLOCK, READCOMMITTEDLOCK)";

        return $"""
            DELETE reservation
            FROM (
                SELECT TOP (@batchSize) {string.Join(", ", key)}
                FROM {table.Sql} {hint}
                WHERE {expired}
            ) AS expired
            INNER LOOP JOIN {table.Sql} AS reservation {hint}
                ON {string.Join(" AND ", key.Select(static column => $"reservation.{column} = expired.{column}"))}
            WHERE reservation.{expired};
            """;
    }

    public async Task<JobIdempotencyEnqueueResult> WriteIdempotentTimeJobAsync(
        TimeJobEntity job,
        string idempotencyKey,
        TimeSpan idempotencyTtl,
        TimeJobDueTimeSeeder? seeder,
        IRelationalUnitOfWorkResource relationalResource,
        CancellationToken cancellationToken = default
    )
    {
        ValidateContext(relationalResource, CoordinatedContextValidation.Idempotency);
        var session = _runner.Session(relationalResource.Connection, relationalResource.Transaction);

        // A failed write must leave the caller's entity as it was.
        var candidate = job.Clone();
        var result = await _IdempotencyEnqueueAsync(
                session,
                candidate,
                idempotencyKey,
                idempotencyTtl,
                seeder,
                cancellationToken
            )
            .ConfigureAwait(false);
        _CopyPersistedIdempotentState(job, candidate, result);

        return result with
        {
            IsProvisional = true,
        };
    }

    // Runs on an autonomous or a caller-owned transaction; it never starts or commits one.
    private async Task<JobIdempotencyEnqueueResult> _IdempotencyEnqueueAsync(
        JobsSession session,
        TimeJobEntity job,
        string idempotencyKey,
        TimeSpan idempotencyTtl,
        TimeJobDueTimeSeeder? seeder,
        CancellationToken cancellationToken
    )
    {
        JobIntentFingerprint.RejectOrdinaryMutation(job);
        _RejectCallerWorkflowMetadata(job);
        var scopeKey = JobContract.CanonicalScopeKey(job.TenantId);
        await JobsKeyLock
            .AcquireIdempotencyAsync(
                session,
                scopeKey,
                job.Function,
                job.ContractVersion,
                idempotencyKey,
                cancellationToken
            )
            .ConfigureAwait(false);

        var table = Tables.IdempotencyReservations;
        var identity =
            $"{table.ScopeKey} = @scopeKey AND {table.Function} = @function "
            + $"AND {table.ContractVersion} = @contractVersion AND {table.IdempotencyKey} = @idempotencyKey";

        JobsCommand BindIdentity(JobsCommand command)
        {
            return command
                .Text("scopeKey", scopeKey, JobsColumnLengths.Name)
                .Text("function", job.Function, JobsColumnLengths.Name)
                .Text("contractVersion", job.ContractVersion, JobsColumnLengths.Version)
                .Text("idempotencyKey", idempotencyKey, JobsColumnLengths.Name);
        }

        JobIdempotencyReservationEntity? reservation;

        await using (var read = session.Command($"SELECT {table.ColumnList} FROM {table.Sql} WHERE {identity}"))
        {
            reservation = await BindIdentity(read)
                .ReadFirstAsync(JobsRows.IdempotencyReservation, cancellationToken)
                .ConfigureAwait(false);
        }

        var now = await _StoreNowAsync(session, cancellationToken).ConfigureAwait(false);

        if (reservation is not null && reservation.ExpiresAt > now)
        {
            // The payload is not identity: return the first caller's job without inserting.
            return new JobIdempotencyEnqueueResult(reservation.JobId, Created: false);
        }

        var (rows, hasParentReferences) = _PrepareOrdinaryInsert([job]);

        // The statement clock that decided expiry also anchors a relative due time, so the due time cannot predate the
        // reservation.
        if (seeder is not null)
        {
            TimeJobDueTimeSeeding.Apply([job], seeder, now);
        }

        if (hasParentReferences)
        {
            await _GuardParentReferencesAsync(session, rows, added: rows, cancellationToken).ConfigureAwait(false);
        }

        // The jobs go first: a rejected job then leaves no reservation pointing at it, also in a caller's transaction
        // that survives a failed statement.
        await session.InsertTimeJobsAsync(rows, cancellationToken).ConfigureAwait(false);

        if (reservation is not null)
        {
            // Deleted and inserted fresh rather than updated, because the sweep may delete the expired row concurrently:
            // an update would then match no row, while a delete that finds it gone is harmless.
            await using var delete = session.Command(
                $"DELETE FROM {table.Sql} WHERE {identity} AND {table.ExpiresAt} <= @now"
            );
            await BindIdentity(delete).Instant("now", now).ExecuteAsync(cancellationToken).ConfigureAwait(false);
        }

        await using var insert = session.Command(
            $"""
            INSERT INTO {table.Sql} ({table.ScopeKey}, {table.Function}, {table.ContractVersion}, {table.IdempotencyKey},
                {table.TenantId}, {table.JobId}, {table.ExpiresAt}, {table.CreatedAt}, {table.UpdatedAt})
            VALUES (@scopeKey, @function, @contractVersion, @idempotencyKey, @tenantId, @jobId, @expiresAt, @now, @now)
            """
        );
        await BindIdentity(insert)
            .Text("tenantId", job.TenantId)
            .Guid("jobId", job.Id)
            .Instant("expiresAt", now + idempotencyTtl)
            .Instant("now", now)
            .ExecuteAsync(cancellationToken)
            .ConfigureAwait(false);

        return new JobIdempotencyEnqueueResult(job.Id, Created: true) { StoreNow = seeder is null ? null : now };
    }
}
