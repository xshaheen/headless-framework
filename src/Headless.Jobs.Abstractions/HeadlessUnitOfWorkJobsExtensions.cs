// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.Jobs;

namespace Headless.UnitOfWork;

/// <summary>
/// Adds the enlisted Jobs receivers to <see cref="IUnitOfWork" />, so a job scheduled inside a transaction is
/// reached from the unit it enlists in and needs no second import to discover.
/// </summary>
public static class HeadlessUnitOfWorkJobsExtensions
{
    private const string _NotRegisteredMessage =
        "No Jobs feature is registered for this unit of work. Call AddHeadlessJobs during startup to register it.";

    extension(IUnitOfWork unitOfWork)
    {
        /// <summary>
        /// Gets the job scheduling bound to this unit: every operation on it writes inside this unit's transaction, and a
        /// rollback discards it. The injected <see cref="IJobScheduler" /> is the autonomous counterpart, and the only
        /// home of the operations that always commit on their own, such as cancel, pause, and requeue.
        /// </summary>
        /// <remarks>
        /// Cheap enough to read at each call site: the binding is created once per unit, on the first read, and kept as
        /// unit-local state. The unit's relational resource is checked when a schedule runs.
        /// </remarks>
        /// <exception cref="ArgumentNullException">The unit of work is <see langword="null" />.</exception>
        /// <exception cref="InvalidOperationException">No Jobs feature is registered in this host, or the unit is no longer active.</exception>
        /// <exception cref="ObjectDisposedException">This handle was disposed.</exception>
        public UnitOfWorkJobs Jobs
        {
            get
            {
                // Bind before GetOrAdd: binding keeps its own unit-local state, and the two factories must not nest.
                var scheduler = _Feature(unitOfWork).Bind(unitOfWork);

                return unitOfWork.GetOrAdd(scheduler, static (_, scheduler) => new UnitOfWorkJobs(scheduler));
            }
        }

        /// <summary>Gets the time-job entity writes bound to this unit; see <see cref="Jobs" />.</summary>
        public UnitOfWorkTimeJobs TimeJobs
        {
            get
            {
                var manager = _Feature(unitOfWork).BindTimeJobs(unitOfWork);

                return unitOfWork.GetOrAdd(manager, static (_, manager) => new UnitOfWorkTimeJobs(manager));
            }
        }

        /// <summary>Gets the cron-job entity writes bound to this unit; see <see cref="Jobs" />.</summary>
        public UnitOfWorkCronJobs CronJobs
        {
            get
            {
                var manager = _Feature(unitOfWork).BindCronJobs(unitOfWork);

                return unitOfWork.GetOrAdd(manager, static (_, manager) => new UnitOfWorkCronJobs(manager));
            }
        }

        /// <summary>
        /// Gets the job reads bound to this unit: each runs inside this unit's transaction, so it sees the jobs the unit
        /// has written. The injected <see cref="IJobInspector" /> reads committed state.
        /// </summary>
        /// <remarks>
        /// The unit must still be active and carry a relational resource for the job store when a read runs; otherwise
        /// the read throws <see cref="InvalidOperationException" />.
        /// </remarks>
        /// <exception cref="ArgumentNullException">The unit of work is <see langword="null" />.</exception>
        /// <exception cref="InvalidOperationException">No Jobs feature is registered in this host, or the unit is no longer active.</exception>
        /// <exception cref="ObjectDisposedException">This handle was disposed.</exception>
        public IJobInspector JobInspector => _Feature(unitOfWork).BindInspector(unitOfWork);
    }

    private static IUnitOfWorkJobs _Feature(IUnitOfWork unitOfWork)
    {
        Argument.IsNotNull(unitOfWork);

        return unitOfWork.GetFeature<IUnitOfWorkJobs>() ?? throw new InvalidOperationException(_NotRegisteredMessage);
    }
}
