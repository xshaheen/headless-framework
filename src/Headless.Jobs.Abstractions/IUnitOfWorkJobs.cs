// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.ComponentModel;
using Headless.UnitOfWork;

namespace Headless.Jobs;

/// <summary>
/// Plumbing behind <c>unit.Jobs</c>: the enlisted scheduling feature <c>AddHeadlessJobs</c> registers, which a
/// unit of work resolves through <see cref="IUnitOfWork.GetFeature{TFeature}" />. Application code uses the
/// accessors on the unit, which supply it; this interface is public only so the unit-of-work packages can hand it
/// out without referencing Jobs.
/// </summary>
/// <remarks>
/// Enlisted writes (adds, signals, keyed schedule and replace, and <see cref="IJobScheduler.CancelKeyedAsync" />) run
/// inside the given unit's transaction — the row becomes visible when the unit completes and is discarded when it rolls
/// back — and refuse rather than degrade when the unit carries no live relational resource for the job store. Updates,
/// deletes, <see cref="IJobScheduler.CancelAsync" />, pause, resume, requeue, and workflow cancel or repair operations
/// do not enlist and commit immediately on their own transaction. An injected <see cref="IJobScheduler" /> or manager
/// is the autonomous counterpart for every write.
/// </remarks>
[EditorBrowsable(EditorBrowsableState.Never)]
public interface IUnitOfWorkJobs : IUnitOfWorkFeature
{
    /// <summary>
    /// Returns a scheduler bound to <paramref name="unitOfWork" /> whose adds, signals, keyed schedule/replace, and
    /// <see cref="IJobScheduler.CancelKeyedAsync" /> enlist in the unit's transaction; cancel-by-id, pause, resume,
    /// requeue, and workflow cancel or repair commit autonomously.
    /// </summary>
    /// <param name="unitOfWork">The unit whose transaction the enlisted job rows are written in.</param>
    IJobScheduler Bind(IUnitOfWork unitOfWork);

    /// <summary>
    /// Returns a time-job manager bound to <paramref name="unitOfWork" /> whose adds enlist in the unit's transaction;
    /// updates and deletes commit autonomously.
    /// </summary>
    /// <typeparam name="TTimeJob">The host's time-job entity type, as registered with <c>AddHeadlessJobs</c>.</typeparam>
    /// <param name="unitOfWork">The unit whose transaction the enlisted job rows are written in.</param>
    /// <exception cref="InvalidOperationException"><typeparamref name="TTimeJob" /> is not the registered entity type.</exception>
    ITimeJobManager<TTimeJob> BindTimeJobs<TTimeJob>(IUnitOfWork unitOfWork)
        where TTimeJob : TimeJobEntity<TTimeJob>, new();

    /// <summary>
    /// Returns a cron-job manager bound to <paramref name="unitOfWork" /> whose adds enlist in the unit's transaction;
    /// updates and deletes commit autonomously.
    /// </summary>
    /// <typeparam name="TCronJob">The host's cron-job entity type, as registered with <c>AddHeadlessJobs</c>.</typeparam>
    /// <param name="unitOfWork">The unit whose transaction the enlisted job rows are written in.</param>
    /// <exception cref="InvalidOperationException"><typeparamref name="TCronJob" /> is not the registered entity type.</exception>
    ICronJobManager<TCronJob> BindCronJobs<TCronJob>(IUnitOfWork unitOfWork)
        where TCronJob : CronJobEntity, new();
}
