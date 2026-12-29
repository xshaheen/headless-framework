// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Jobs;

/// <summary>
/// Application-facing manager for cron job definitions: create, update, and delete a definition plus their
/// batch variants. The scheduler materializes recurring occurrences from these definitions. Resolved from DI
/// as <see cref="ICronJobManager"/>. The injected manager writes autonomously via the configured
/// <c>IJobPersistenceProvider</c>; the manager returned by <c>unit.CronJobs</c> writes inside that
/// unit's transaction (see <c>AddAsync</c>).
/// </summary>
public interface ICronJobManager
{
    /// <summary>Enqueues a cron job and returns the persisted entity.</summary>
    /// <remarks>
    /// The receiver decides enlistment. The manager from <c>unit.CronJobs</c> writes the row inside
    /// the unit's transaction and defers cron-cache invalidation / scheduler-restart / notify to post-commit; the
    /// returned entity then means the row commits with the unit, not that the side effects ran. The injected manager
    /// never enlists: it inserts the row directly and runs the side effects in-band. Any failure throws — so an
    /// enlisted caller's unit of work rolls back rather than completing without the job row. (Update/Delete keep
    /// returning <see cref="JobResult{CronJobEntity}" />; only the Add path throws.)
    /// </remarks>
    /// <exception cref="Headless.Jobs.JobValidationException">
    /// The job failed validation (unknown function or unparseable cron expression).
    /// </exception>
    /// <exception cref="InvalidOperationException">
    /// On the enlisted manager only: the unit carries no live relational resource, its resource is dead or belongs
    /// to another database, or the configured persistence provider cannot write inside it (a mis-wire).
    /// </exception>
    Task<CronJobEntity> AddAsync(CronJobEntity entity, CancellationToken cancellationToken = default);

    /// <summary>Updates an existing cron job definition and returns the result.</summary>
    Task<JobResult<CronJobEntity>> UpdateAsync(CronJobEntity cronJob, CancellationToken cancellationToken = default);

    /// <summary>Deletes the cron job definition with the given identifier and returns the result.</summary>
    Task<JobResult<CronJobEntity>> DeleteAsync(Guid id, CancellationToken cancellationToken = default);

    // Batch operations

    /// <inheritdoc cref="AddAsync" />
    /// <exception cref="Headless.Jobs.JobValidationException">
    /// One or more jobs failed validation; <see cref="Headless.Jobs.JobValidationException.Errors" /> lists each.
    /// </exception>
    Task<List<CronJobEntity>> AddBatchAsync(
        List<CronJobEntity> entities,
        CancellationToken cancellationToken = default
    );

    /// <summary>Updates a batch of cron job definitions and returns the aggregated result.</summary>
    Task<JobResult<List<CronJobEntity>>> UpdateBatchAsync(
        List<CronJobEntity> cronJobs,
        CancellationToken cancellationToken = default
    );

    /// <summary>Deletes the cron job definitions with the given identifiers and returns the aggregated result.</summary>
    Task<JobResult<CronJobEntity>> DeleteBatchAsync(List<Guid> ids, CancellationToken cancellationToken = default);
}
