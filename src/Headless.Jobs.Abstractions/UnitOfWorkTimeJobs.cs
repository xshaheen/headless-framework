// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Jobs;

/// <summary>
/// Adds time jobs inside one unit of work, returned by <c>unit.TimeJobs</c>. A row written through it
/// exists only when that unit commits.
/// </summary>
/// <remarks>
/// Update and delete always commit on their own, so they stay on the injected <see cref="ITimeJobManager" />:
/// call them after the unit commits. One binding per unit, kept as unit-local state; it owns nothing to dispose.
/// </remarks>
public sealed class UnitOfWorkTimeJobs
{
    private readonly ITimeJobManager _manager;

    internal UnitOfWorkTimeJobs(ITimeJobManager manager) => _manager = manager;

    /// <inheritdoc cref="ITimeJobManager.ScheduleKeyedAsync(JobKey, TimeJobEntity, long?, CancellationToken)"/>
    public Task<JobScheduleResult> ScheduleKeyedAsync(
        JobKey key,
        TimeJobEntity entity,
        long? expectedGeneration = null,
        CancellationToken cancellationToken = default
    ) => _manager.ScheduleKeyedAsync(key, entity, expectedGeneration, cancellationToken);

    /// <inheritdoc cref="ITimeJobManager.CancelKeyedAsync(JobKeyScope, JobKey, long, CancellationToken)"/>
    public Task<JobScheduleResult> CancelKeyedAsync(
        JobKeyScope scope,
        JobKey key,
        long expectedGeneration,
        CancellationToken cancellationToken = default
    ) => _manager.CancelKeyedAsync(scope, key, expectedGeneration, cancellationToken);

    /// <inheritdoc cref="ITimeJobManager.AddAsync(TimeJobEntity, CancellationToken)"/>
    public Task<TimeJobEntity> AddAsync(TimeJobEntity entity, CancellationToken cancellationToken = default) =>
        _manager.AddAsync(entity, cancellationToken);

    /// <inheritdoc cref="ITimeJobManager.AddIdempotentAsync(TimeJobEntity, string, TimeSpan, CancellationToken)"/>
    public Task<TimeJobEntity> AddIdempotentAsync(
        TimeJobEntity entity,
        string idempotencyKey,
        TimeSpan idempotencyTtl,
        CancellationToken cancellationToken = default
    ) => _manager.AddIdempotentAsync(entity, idempotencyKey, idempotencyTtl, cancellationToken);

    /// <inheritdoc cref="ITimeJobManager.AddAsync(TimeJobEntity, TimeSpan, CancellationToken)"/>
    public Task<TimeJobEntity> AddAsync(
        TimeJobEntity entity,
        TimeSpan delay,
        CancellationToken cancellationToken = default
    ) => _manager.AddAsync(entity, delay, cancellationToken);

    /// <inheritdoc cref="ITimeJobManager.AddIdempotentAsync(TimeJobEntity, string, TimeSpan, TimeSpan, CancellationToken)"/>
    public Task<TimeJobEntity> AddIdempotentAsync(
        TimeJobEntity entity,
        string idempotencyKey,
        TimeSpan idempotencyTtl,
        TimeSpan delay,
        CancellationToken cancellationToken = default
    ) => _manager.AddIdempotentAsync(entity, idempotencyKey, idempotencyTtl, delay, cancellationToken);

    /// <inheritdoc cref="ITimeJobManager.AddBatchAsync(List{TimeJobEntity}, CancellationToken)"/>
    public Task<List<TimeJobEntity>> AddBatchAsync(
        List<TimeJobEntity> entities,
        CancellationToken cancellationToken = default
    ) => _manager.AddBatchAsync(entities, cancellationToken);
}
