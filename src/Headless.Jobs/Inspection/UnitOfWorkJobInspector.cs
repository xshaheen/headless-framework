// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.MultiTenancy;
using Headless.UnitOfWork;

namespace Headless.Jobs;

/// <summary>
/// Reads job state inside one unit of work's transaction. It never falls back to a committed read: a unit that cannot
/// carry the read refuses it.
/// </summary>
internal sealed class UnitOfWorkJobInspector(
    IUnitOfWork unitOfWork,
    IJobPersistenceProvider persistenceProvider,
    ICurrentTenant? currentTenant
) : IJobInspector
{
    public async Task<JobRunSummary?> GetRunAsync(Guid id, CancellationToken cancellationToken = default)
    {
        var tenant = JobTenantScope.Resolve(requested: null, currentTenant?.Id);
        var (writer, resource) = _Enlist();
        var run = await writer.ReadRunAsync(id, resource, cancellationToken).ConfigureAwait(false);

        return run is not null && tenant.Matches(run.TenantId) ? run : null;
    }

    public Task<JobRunPage> ListRunsAsync(
        JobRunQuery query,
        JobRunCursor? after = null,
        int pageSize = 50,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(query);
        Argument.IsPositive(pageSize);
        var scoped = query with { Tenant = JobTenantScope.Resolve(query.Tenant, currentTenant?.Id) };
        var (writer, resource) = _Enlist();

        return JobRunReads.ListAsync(scoped, after, pageSize, (kind, position) =>
            writer.ReadRunRowsAsync(kind, scoped, position, pageSize, resource, cancellationToken)
        );
    }

    public async Task<SchedulePolicy?> GetSchedulePolicyAsync(
        string name,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(name);
        var policies = await ListSchedulePoliciesAsync(cancellationToken).ConfigureAwait(false);

        return policies.FirstOrDefault(x => string.Equals(x.Name, name, StringComparison.Ordinal));
    }

    public async Task<IReadOnlyList<SchedulePolicy>> ListSchedulePoliciesAsync(
        CancellationToken cancellationToken = default
    )
    {
        var (writer, resource) = _Enlist();
        var snapshot = await writer.ReadSchedulePoliciesAsync(resource, cancellationToken).ConfigureAwait(false);

        return [.. snapshot.Policies.OrderBy(x => x.Name, StringComparer.Ordinal)];
    }

    public Task<JobRunCount> CountRunsAsync(
        JobRunQuery query,
        int cap = JobRunCount.DefaultCap,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(query);
        Argument.IsPositive(cap);
        var scoped = query with { Tenant = JobTenantScope.Resolve(query.Tenant, currentTenant?.Id) };
        var (writer, resource) = _Enlist();

        return JobRunReads.CountAsync(scoped, cap, (kind, limit) =>
            writer.CountRunRowsAsync(kind, scoped, limit, resource, cancellationToken)
        );
    }

    public Task<IReadOnlySet<Guid>> GetLiveJobIdsAsync(
        IReadOnlyCollection<Guid> jobIds,
        CancellationToken cancellationToken = default
    ) => GetLiveJobIdsAsync(jobIds, tenant: null, cancellationToken);

    public Task<IReadOnlySet<Guid>> GetLiveJobIdsAsync(
        IReadOnlyCollection<Guid> jobIds,
        JobTenantFilter? tenant,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(jobIds);
        var scoped = JobTenantScope.Resolve(tenant, currentTenant?.Id);
        var (writer, resource) = _Enlist();

        return jobIds.Count == 0
            ? Task.FromResult<IReadOnlySet<Guid>>(new HashSet<Guid>())
            : writer.ReadLiveJobIdsAsync(jobIds, scoped, resource, cancellationToken);
    }

    public Task<IReadOnlySet<string>> GetLiveCorrelationIdsAsync(
        IReadOnlyCollection<string> correlationIds,
        CancellationToken cancellationToken = default
    ) => GetLiveCorrelationIdsAsync(correlationIds, tenant: null, cancellationToken);

    public Task<IReadOnlySet<string>> GetLiveCorrelationIdsAsync(
        IReadOnlyCollection<string> correlationIds,
        JobTenantFilter? tenant,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(correlationIds);
        var scoped = JobTenantScope.Resolve(tenant, currentTenant?.Id);
        var (writer, resource) = _Enlist();

        return correlationIds.Count == 0
            ? Task.FromResult<IReadOnlySet<string>>(new HashSet<string>(StringComparer.Ordinal))
            : writer.ReadLiveCorrelationIdsAsync(correlationIds, scoped, resource, cancellationToken);
    }

    public Task<KeyedJobSnapshot?> FindByBusinessKeyAsync(
        JobKeyScope scope,
        JobKey key,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(scope);
        Argument.IsNotNull(key);
        JobTenantScope.EnsureAllowed(scope, currentTenant?.Id);
        var (writer, resource) = _Enlist();

        return writer.FindKeyedJobAsync(scope, key, resource, cancellationToken);
    }

    // Checked on every read, because an inspector can be held past its unit.
    private (ICoordinatedJobWriter Writer, IRelationalUnitOfWorkResource Resource) _Enlist()
    {
        // A handle keeps reporting its state and resource after disposal; the feature lookup is what refuses it.
        _ = unitOfWork.GetFeature<IUnitOfWorkJobs>();

        if (unitOfWork is not { State: UnitOfWorkState.Active, Resource: IRelationalUnitOfWorkResource resource })
        {
            throw new InvalidOperationException(
                "Reading through unit.JobInspector requires an active unit of work with a live relational resource "
                    + "for the job store. Use an injected IJobInspector to read committed state."
            );
        }

        if (persistenceProvider is not ICoordinatedJobWriter writer)
        {
            throw new InvalidOperationException(
                "The configured job persistence provider cannot read inside a unit of work. Use an injected "
                    + "IJobInspector to read committed state."
            );
        }

        writer.ValidateContext(resource);

        return (writer, resource);
    }
}
