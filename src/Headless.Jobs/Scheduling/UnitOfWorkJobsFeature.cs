// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.Jobs.Managers;
using Headless.MultiTenancy;
using Headless.UnitOfWork;

namespace Headless.Jobs;

/// <summary>
/// The enlisted scheduling surface behind <c>unit.Jobs</c>: binds the singleton core to the caller's unit through
/// a facade that passes it into every coordinated write. A singleton that holds no unit of its own; the bound
/// receivers are created once per unit and kept as unit-local state, so repeated reads allocate nothing.
/// </summary>
internal sealed class UnitOfWorkJobsFeature(
    JobsManager core,
    JobFunctionRegistry functionRegistry,
    IInternalJobManager internalJobManager,
    IJobsHostScheduler jobsHostScheduler,
    JobsRequestSerializationOptions serializationOptions,
    JobSchedulingPolicies policies,
    IJobPersistenceProvider persistenceProvider,
    ICurrentTenant? currentTenant = null,
    SchedulerOptionsBuilder? schedulerOptions = null
) : IUnitOfWorkJobs
{
    public IJobScheduler Bind(IUnitOfWork unitOfWork)
    {
        Argument.IsNotNull(unitOfWork);

        // Resolve the facade outside the scheduler's factory so the two GetOrAdd calls never nest.
        var facade = _Facade(unitOfWork);

        return unitOfWork.GetOrAdd((Feature: this, Facade: facade), static (_, state) =>
            state.Feature._CreateScheduler(state.Facade)
        );
    }

    private JobScheduler _CreateScheduler(JobsManagerFacade facade) =>
        new(
            facade,
            facade,
            functionRegistry,
            internalJobManager,
            jobsHostScheduler,
            serializationOptions,
            policies,
            schedulerOptions,
            persistenceProvider: persistenceProvider,
            currentTenant: currentTenant
        );

    public ITimeJobManager BindTimeJobs(IUnitOfWork unitOfWork)
    {
        Argument.IsNotNull(unitOfWork);

        return _Facade(unitOfWork);
    }

    public ICronJobManager BindCronJobs(IUnitOfWork unitOfWork)
    {
        Argument.IsNotNull(unitOfWork);

        return _Facade(unitOfWork);
    }

    public IJobInspector BindInspector(IUnitOfWork unitOfWork)
    {
        Argument.IsNotNull(unitOfWork);

        return unitOfWork.GetOrAdd((Persistence: persistenceProvider, Tenant: currentTenant), static (unit, state) =>
            new UnitOfWorkJobInspector(unit, state.Persistence, state.Tenant)
        );
    }

    // One facade per unit serves all three receivers: it implements both manager interfaces and the scheduler
    // wraps it.
    private JobsManagerFacade _Facade(IUnitOfWork unitOfWork) =>
        unitOfWork.GetOrAdd(core, static (unit, core) => new JobsManagerFacade(core, unit));
}
