// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Globalization;
using System.Runtime.ExceptionServices;
using Headless.Checks;
using Headless.Internal;
using Headless.Jobs.Internal;
using Headless.UnitOfWork.Internal;
using Microsoft.EntityFrameworkCore;

#pragma warning disable MA0133 // EF must keep DateTime.UtcNow in expression trees so providers translate the database clock before the DateTimeOffset comparison.
namespace Headless.Jobs.Infrastructure;

// Idempotent enqueue for the relational provider: the same kernel as keyed scheduling — transaction-owned
// advisory lock on the reservation identity, store statement clock for expiry, insert-or-observe inside one
// transaction — so PostgreSQL and SQL Server share identical semantics with no per-backend SQL.
internal sealed partial class JobsEfCorePersistenceProvider<TDbContext>
    where TDbContext : DbContext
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

        var (result, persisted) = await _ExecuteKeyedTransactionAsync(
                async (context, ct) =>
                {
                    // Clone so a rolled-back attempt never leaves durable stamps on the caller's entity.
                    var candidate = job.Clone();
                    var outcome = await _AddIdempotentAsync(
                            context,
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

        // Preserve the successful input-entity updates (mirrors the keyed kernel) so the manager's caller sees
        // the durable state. A hit replaces the pre-stamped id with the reservation's stored job id; a creation also
        // carries back the due time the store resolved.
        _CopyPersistedIdempotentState(job, persisted, result);

        return result;
    }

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

    public Task<int> DeleteExpiredIdempotencyReservationsAsync(CancellationToken cancellationToken = default)
    {
        // Each statement commits alone only while the connection is outside the caller's TransactionScope.
        return AmbientTransaction.RunSuppressedAsync((self: this, cancellationToken), static state =>
            state.self._DeleteExpiredIdempotencyReservationsCoreAsync(state.cancellationToken)
        );
    }

    private async Task<int> _DeleteExpiredIdempotencyReservationsCoreAsync(CancellationToken cancellationToken)
    {
        var total = 0;

        for (var batch = 0; batch < _IdempotencySweepMaxBatches; batch++)
        {
            // Each batch is its own autocommit statement, so DateTime.UtcNow translates to the store's clock at that
            // statement and no batch holds its row locks past its own delete. An enqueue that holds the key's lock
            // and replaces an expired row deletes it itself, so losing this race to it is harmless either way.
            await using var dbContext = await DbContextFactory
                .CreateDbContextAsync(cancellationToken)
                .ConfigureAwait(false);

            if (dbContext.Model.FindEntityType(typeof(JobIdempotencyReservationEntity))?.GetTableName() is null)
            {
                // A context that never mapped the reservation table never took an idempotent enqueue.
                return 0;
            }

            var deleted = await dbContext
                .RunCancellableStatementAsync(
                    ct => _DeleteExpiredReservationBatchAsync(dbContext, ct),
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

    private static Task<int> _DeleteExpiredReservationBatchAsync(
        TDbContext dbContext,
        CancellationToken cancellationToken
    )
    {
        if (!string.Equals(dbContext.Database.ProviderName, JobsSqlDialects.SqlServer, StringComparison.Ordinal))
        {
            return dbContext
                .Set<JobIdempotencyReservationEntity>()
                .Where(x => x.ExpiresAt <= DateTime.UtcNow)
                .Take(_IdempotencySweepBatchSize)
                .ExecuteDeleteAsync(cancellationToken);
        }

        // An enqueue that replaces an expired reservation locks the row and then its expiry index entry. A delete that found
        // the row through that index and waited for it would deadlock with the enqueue, so it skips a locked row, and the
        // next sweep finds it. The expiry index holds every key column, so its search never reads the row itself: the join
        // back to the table does, and its hint is the one that skips. LOOP keeps the index search first. EF Core can put
        // no hint on a delete.
        var table = JobsEntityTable.For<JobIdempotencyReservationEntity>(dbContext);
        var expiresAt = table.Column(nameof(JobIdempotencyReservationEntity.ExpiresAt));
        string[] key =
        [
            table.Column(nameof(JobIdempotencyReservationEntity.ScopeKey)),
            table.Column(nameof(JobIdempotencyReservationEntity.Function)),
            table.Column(nameof(JobIdempotencyReservationEntity.ContractVersion)),
            table.Column(nameof(JobIdempotencyReservationEntity.IdempotencyKey)),
        ];
        var size = _IdempotencySweepBatchSize.ToString(CultureInfo.InvariantCulture);
        var sql = $"""
            DELETE reservation
            FROM (
                SELECT TOP ({size}) {string.Join(", ", key)}
                FROM {table.Name} {JobsSqlDialects.SqlServerSkipLockedDeleteHint}
                WHERE {expiresAt} <= TODATETIMEOFFSET(SYSUTCDATETIME(), 0)
            ) AS expired
            INNER LOOP JOIN {table.Name} AS reservation {JobsSqlDialects.SqlServerSkipLockedDeleteHint}
                ON {string.Join(" AND ", key.Select(static column => $"reservation.{column} = expired.{column}"))}
            WHERE reservation.{expiresAt} <= TODATETIMEOFFSET(SYSUTCDATETIME(), 0);
            """;

        return dbContext.Database.ExecuteSqlRawAsync(sql, cancellationToken);
    }

    // The supplied-context kernel also serves a caller-owned transaction; it never commits or starts a transaction.
    private async Task<JobIdempotencyEnqueueResult> _AddIdempotentAsync(
        TDbContext context,
        TimeJobEntity job,
        string idempotencyKey,
        TimeSpan idempotencyTtl,
        TimeJobDueTimeSeeder? seeder,
        CancellationToken cancellationToken
    )
    {
        JobsIdempotencyModelConfiguration.ValidateOrdinalScope(context);
        JobIntentFingerprint.RejectOrdinaryMutation(job);
        _RejectCallerWorkflowMetadata(job);
        var scopeKey = JobContract.CanonicalScopeKey(job.TenantId);
        await JobsKeyLock
            .AcquireIdempotencyAsync(
                context,
                scopeKey,
                job.Function,
                job.ContractVersion,
                idempotencyKey,
                cancellationToken
            )
            .ConfigureAwait(false);

        var reservation = await context
            .Set<JobIdempotencyReservationEntity>()
            .FindAsync([scopeKey, job.Function, job.ContractVersion, idempotencyKey], cancellationToken)
            .ConfigureAwait(false);

        var now = await JobsStoreClock.GetStatementUtcNowAsync(context, cancellationToken).ConfigureAwait(false);
        if (reservation is not null && reservation.ExpiresAt > now)
        {
            // Dedup hit: the payload is not identity; return the first caller's job without inserting.
            return new JobIdempotencyEnqueueResult(reservation.JobId, Created: false);
        }

        // Winner (no reservation, or expired): the entity's pre-stamped id becomes the reserved job id.
        if (job.Id == Guid.Empty)
        {
            job.Id = GuidGenerator.Create();
        }

        if (reservation is not null)
        {
            // Post-expiry replacement: exactly one contender reaches here per lock generation; losers observe the
            // winner's row after the winner's commit. The expired row is deleted and inserted fresh rather than
            // updated, because the fallback sweep may delete it concurrently: an update would then match no row and
            // fail the enqueue, while a delete that finds the row already gone is harmless. The predicate keeps the
            // statement from touching anything but the expired row this call observed.
            context.Entry(reservation).State = EntityState.Detached;
            await context
                .Set<JobIdempotencyReservationEntity>()
                .Where(x =>
                    x.ScopeKey == scopeKey
                    && x.Function == job.Function
                    && x.ContractVersion == job.ContractVersion
                    && x.IdempotencyKey == idempotencyKey
                    && x.ExpiresAt <= now
                )
                .ExecuteDeleteAsync(cancellationToken)
                .ConfigureAwait(false);
        }

        await context
            .Set<JobIdempotencyReservationEntity>()
            .AddAsync(
                new JobIdempotencyReservationEntity
                {
                    ScopeKey = scopeKey,
                    Function = job.Function,
                    ContractVersion = job.ContractVersion,
                    IdempotencyKey = idempotencyKey,
                    TenantId = job.TenantId,
                    JobId = job.Id,
                    ExpiresAt = now + idempotencyTtl,
                    CreatedAt = now,
                    UpdatedAt = now,
                },
                cancellationToken
            )
            .ConfigureAwait(false);

        // The statement clock that just decided the reservation's expiry also anchors a relative due time, so one read
        // serves both and the due time cannot predate the reservation.
        if (seeder is not null)
        {
            TimeJobDueTimeSeeding.Apply([job], seeder, now);
        }

        await context.Set<TimeJobEntity>().AddAsync(job, cancellationToken).ConfigureAwait(false);
        var hasParentReferences = job.ParentId is not null || job.Parent is not null || job.Children is { Count: > 0 };
        if (hasParentReferences)
        {
            await _GuardTimeJobParentReferencesAsync(
                    context,
                    context.ChangeTracker.Entries<TimeJobEntity>().Select(entry => entry.Entity.Id),
                    cancellationToken
                )
                .ConfigureAwait(false);
        }

        await context.SaveChangesAndStampAsync(cancellationToken).ConfigureAwait(false);
        return new JobIdempotencyEnqueueResult(job.Id, Created: true) { StoreNow = seeder is null ? null : now };
    }
}
