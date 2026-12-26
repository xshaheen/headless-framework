// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Jobs;

/// <summary>
/// Adds cron jobs inside one unit of work, returned by <c>unit.CronJobs&lt;TCronJob&gt;()</c>. A row written through it
/// exists only when that unit commits.
/// </summary>
/// <remarks>
/// Update and delete always commit on their own, so they stay on the injected <see cref="ICronJobManager{TCronJob}" />:
/// call them after the unit commits. One binding per unit, kept as unit-local state; it owns nothing to dispose.
/// </remarks>
/// <typeparam name="TCronJob">The host's cron-job entity type.</typeparam>
[PublicAPI]
public sealed class UnitOfWorkCronJobs<TCronJob>
    where TCronJob : CronJobEntity
{
    private readonly ICronJobManager<TCronJob> _manager;

    internal UnitOfWorkCronJobs(ICronJobManager<TCronJob> manager) => _manager = manager;

    /// <inheritdoc cref="ICronJobManager{TCronJob}.AddAsync(TCronJob, CancellationToken)"/>
    public Task<TCronJob> AddAsync(TCronJob entity, CancellationToken cancellationToken = default) =>
        _manager.AddAsync(entity, cancellationToken);

    /// <inheritdoc cref="ICronJobManager{TCronJob}.AddBatchAsync(List{TCronJob}, CancellationToken)"/>
    public Task<List<TCronJob>> AddBatchAsync(List<TCronJob> entities, CancellationToken cancellationToken = default) =>
        _manager.AddBatchAsync(entities, cancellationToken);
}
