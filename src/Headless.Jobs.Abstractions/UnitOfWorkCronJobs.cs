// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Jobs;

/// <summary>
/// Adds cron jobs inside one unit of work, returned by <c>unit.CronJobs</c>. A row written through it
/// exists only when that unit commits.
/// </summary>
/// <remarks>
/// Update and delete always commit on their own, so they stay on the injected <see cref="ICronJobManager" />:
/// call them after the unit commits. One binding per unit, kept as unit-local state; it owns nothing to dispose.
/// </remarks>
public sealed class UnitOfWorkCronJobs
{
    private readonly ICronJobManager _manager;

    internal UnitOfWorkCronJobs(ICronJobManager manager) => _manager = manager;

    /// <inheritdoc cref="ICronJobManager.AddAsync(CronJobEntity, CancellationToken)"/>
    public Task<CronJobEntity> AddAsync(CronJobEntity entity, CancellationToken cancellationToken = default) =>
        _manager.AddAsync(entity, cancellationToken);

    /// <inheritdoc cref="ICronJobManager.AddBatchAsync(List{CronJobEntity}, CancellationToken)"/>
    public Task<List<CronJobEntity>> AddBatchAsync(
        List<CronJobEntity> entities,
        CancellationToken cancellationToken = default
    ) => _manager.AddBatchAsync(entities, cancellationToken);
}
