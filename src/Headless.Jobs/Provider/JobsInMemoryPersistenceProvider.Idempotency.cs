// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.Jobs.Internal;

namespace Headless.Jobs.Provider;

// Idempotent enqueue for the in-memory provider: the same reservation lifecycle as the relational kernel, with
// _keyedOperations playing the advisory-lock role and the injected TimeProvider playing the store clock.
internal sealed partial class JobsInMemoryPersistenceProvider
{
    // Composite reservation identity; tuple equality is ordinal and keeps tenant scopes distinct from system scope.
    private readonly Dictionary<
        (string ScopeKey, string Function, string ContractVersion, string IdempotencyKey),
        (Guid JobId, DateTimeOffset ExpiresAt)
    > _idempotencyReservations = [];

    public Task<Guid?> FindIdempotentTimeJobIdAsync(
        TimeJobEntity job,
        string idempotencyKey,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(job);
        cancellationToken.ThrowIfCancellationRequested();

        lock (_keyedOperations)
        {
            var identity = (
                JobContract.CanonicalScopeKey(job.TenantId),
                job.Function,
                job.ContractVersion,
                idempotencyKey
            );
            var live =
                _idempotencyReservations.TryGetValue(identity, out var reservation)
                && reservation.ExpiresAt > _timeProvider.GetUtcNow();

            return Task.FromResult(live ? reservation!.JobId : (Guid?)null);
        }
    }

    public Task<JobIdempotencyEnqueueResult> AddIdempotentTimeJobAsync(
        TimeJobEntity job,
        string idempotencyKey,
        TimeSpan idempotencyTtl,
        TimeJobDueTimeSeeder? seeder,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(job);
        Argument.IsNotEmpty(idempotencyKey);
        cancellationToken.ThrowIfCancellationRequested();
        JobIntentFingerprint.RejectOrdinaryMutation(job);
        _RejectCallerWorkflowMetadata(job);
        JobContract.ValidateName(idempotencyKey);
        JobContract.ValidateIdempotencyTtl(idempotencyTtl);

        lock (_keyedOperations)
        {
            var identity = (
                JobContract.CanonicalScopeKey(job.TenantId),
                job.Function,
                job.ContractVersion,
                idempotencyKey
            );
            var utcNow = _timeProvider.GetUtcNow();
            if (_idempotencyReservations.TryGetValue(identity, out var reservation) && reservation.ExpiresAt > utcNow)
            {
                // Dedup hit: the payload is not identity; return the first caller's job without inserting.
                job.Id = reservation.JobId;
                return Task.FromResult(new JobIdempotencyEnqueueResult(reservation.JobId, Created: false));
            }

            // Winner (no reservation, or expired): the entity's id becomes the reserved job id. The id and the due time
            // go on a copy, because a due time left on the job of a refused insert would become the fixed due time of
            // its retry.
            var candidate = job.Clone();
            if (candidate.Id == Guid.Empty)
            {
                candidate.Id = _guidGenerator.Create();
            }

            if (seeder is not null)
            {
                TimeJobDueTimeSeeding.Apply([candidate], seeder, utcNow);
            }

            // Insert first: the insert refuses an invalid job by throwing, and a key reserved before that would answer
            // every retry with the id of a job that was never stored.
            if (_AddTickerWithChildren(candidate) == 0)
            {
                throw new InvalidOperationException(
                    $"An idempotent enqueue could not insert job '{job.Function}' because its identifier already exists."
                );
            }

            _idempotencyReservations[identity] = (candidate.Id, utcNow + idempotencyTtl);
            job.Id = candidate.Id;
            job.ScheduledAt = candidate.ScheduledAt;
            job.CopyPersistedChildrenFrom(candidate);

            return Task.FromResult(
                new JobIdempotencyEnqueueResult(job.Id, Created: true) { StoreNow = seeder is null ? null : utcNow }
            );
        }
    }

    public Task<int> DeleteExpiredIdempotencyReservationsAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        lock (_keyedOperations)
        {
            // Same expiry test as the enqueue's dedup check, inverted: a reservation the enqueue would replace is gone.
            var utcNow = _timeProvider.GetUtcNow();
            var deleted = 0;

            foreach (var (identity, reservation) in _idempotencyReservations)
            {
                if (reservation.ExpiresAt <= utcNow && _idempotencyReservations.Remove(identity))
                {
                    deleted++;
                }
            }

            return Task.FromResult(deleted);
        }
    }
}
