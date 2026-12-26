// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Jobs;

/// <summary>
/// Adds time jobs inside one unit of work, returned by <c>unit.TimeJobs&lt;TTimeJob&gt;()</c>. A row written through it
/// exists only when that unit commits.
/// </summary>
/// <remarks>
/// Update and delete always commit on their own, so they stay on the injected <see cref="ITimeJobManager{TTimeJob}" />:
/// call them after the unit commits. One binding per unit, kept as unit-local state; it owns nothing to dispose.
/// </remarks>
/// <typeparam name="TTimeJob">The host's time-job entity type.</typeparam>
[PublicAPI]
public sealed class UnitOfWorkTimeJobs<TTimeJob>
    where TTimeJob : TimeJobEntity<TTimeJob>
{
    private readonly ITimeJobManager<TTimeJob> _manager;

    internal UnitOfWorkTimeJobs(ITimeJobManager<TTimeJob> manager) => _manager = manager;

    /// <inheritdoc cref="ITimeJobManager{TTimeJob}.ScheduleKeyedAsync(JobKey, TTimeJob, long?, CancellationToken)"/>
    public Task<JobScheduleResult> ScheduleKeyedAsync(
        JobKey key,
        TTimeJob entity,
        long? expectedGeneration = null,
        CancellationToken cancellationToken = default
    ) => _manager.ScheduleKeyedAsync(key, entity, expectedGeneration, cancellationToken);

    /// <inheritdoc cref="ITimeJobManager{TTimeJob}.CancelKeyedAsync(JobKeyScope, JobKey, long, CancellationToken)"/>
    public Task<JobScheduleResult> CancelKeyedAsync(
        JobKeyScope scope,
        JobKey key,
        long expectedGeneration,
        CancellationToken cancellationToken = default
    ) => _manager.CancelKeyedAsync(scope, key, expectedGeneration, cancellationToken);

    /// <inheritdoc cref="ITimeJobManager{TTimeJob}.AddAsync(TTimeJob, CancellationToken)"/>
    public Task<TTimeJob> AddAsync(TTimeJob entity, CancellationToken cancellationToken = default) =>
        _manager.AddAsync(entity, cancellationToken);

    /// <inheritdoc cref="ITimeJobManager{TTimeJob}.AddIdempotentAsync(TTimeJob, string, TimeSpan, CancellationToken)"/>
    public Task<TTimeJob> AddIdempotentAsync(
        TTimeJob entity,
        string idempotencyKey,
        TimeSpan idempotencyTtl,
        CancellationToken cancellationToken = default
    ) => _manager.AddIdempotentAsync(entity, idempotencyKey, idempotencyTtl, cancellationToken);

    /// <inheritdoc cref="ITimeJobManager{TTimeJob}.AddAsync(TTimeJob, TimeSpan, CancellationToken)"/>
    public Task<TTimeJob> AddAsync(TTimeJob entity, TimeSpan delay, CancellationToken cancellationToken = default) =>
        _manager.AddAsync(entity, delay, cancellationToken);

    /// <inheritdoc cref="ITimeJobManager{TTimeJob}.AddIdempotentAsync(TTimeJob, string, TimeSpan, TimeSpan, CancellationToken)"/>
    public Task<TTimeJob> AddIdempotentAsync(
        TTimeJob entity,
        string idempotencyKey,
        TimeSpan idempotencyTtl,
        TimeSpan delay,
        CancellationToken cancellationToken = default
    ) => _manager.AddIdempotentAsync(entity, idempotencyKey, idempotencyTtl, delay, cancellationToken);

    /// <inheritdoc cref="ITimeJobManager{TTimeJob}.AddBatchAsync(List{TTimeJob}, CancellationToken)"/>
    public Task<List<TTimeJob>> AddBatchAsync(List<TTimeJob> entities, CancellationToken cancellationToken = default) =>
        _manager.AddBatchAsync(entities, cancellationToken);
}
