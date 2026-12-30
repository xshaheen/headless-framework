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
/// Every add, schedule, keyed change, and signal on a receiver returned here writes inside the given unit's
/// transaction — the row becomes visible when the unit completes and is discarded when it rolls back — and refuses
/// rather than degrades when the unit carries no live relational resource for the job store. The receivers' other
/// members commit on their own even here, so the accessors wrap each receiver in a type without them. An
/// injected <see cref="IJobScheduler" /> or manager is the autonomous counterpart, whose rows survive the caller's
/// rollback.
/// </remarks>
[EditorBrowsable(EditorBrowsableState.Never)]
public interface IUnitOfWorkJobs : IUnitOfWorkFeature
{
    /// <summary>Returns a scheduler whose scheduling writes enlist in <paramref name="unitOfWork" />.</summary>
    /// <param name="unitOfWork">The unit whose transaction the job rows are written in.</param>
    IJobScheduler Bind(IUnitOfWork unitOfWork);

    /// <summary>Returns a time-job manager whose adds and keyed changes enlist in <paramref name="unitOfWork" />.</summary>
    /// <param name="unitOfWork">The unit whose transaction the job rows are written in.</param>
    ITimeJobManager BindTimeJobs(IUnitOfWork unitOfWork);

    /// <summary>Returns a cron-job manager whose adds enlist in <paramref name="unitOfWork" />.</summary>
    /// <param name="unitOfWork">The unit whose transaction the job rows are written in.</param>
    ICronJobManager BindCronJobs(IUnitOfWork unitOfWork);

    /// <summary>Returns an inspector whose reads run inside <paramref name="unitOfWork" />'s transaction.</summary>
    /// <param name="unitOfWork">The unit whose transaction the job rows are read in.</param>
    IJobInspector BindInspector(IUnitOfWork unitOfWork);
}
