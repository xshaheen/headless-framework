// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.MultiTenancy;

namespace Headless.Jobs;

/// <summary>Reads committed job state through the persistence provider.</summary>
internal sealed class JobInspector(IJobPersistenceProvider persistenceProvider, ICurrentTenant? currentTenant = null)
    : IJobInspector
{
    public async Task<JobRunSummary?> GetRunAsync(Guid id, CancellationToken cancellationToken = default)
    {
        var tenant = JobTenantScope.Resolve(requested: null, currentTenant?.Id);
        var run = await persistenceProvider.GetJobRunAsync(id, cancellationToken).ConfigureAwait(false);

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

        return persistenceProvider.ListJobRunsAsync(scoped, after, pageSize, cancellationToken);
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
        var snapshot = await persistenceProvider.GetSchedulePoliciesAsync(cancellationToken).ConfigureAwait(false);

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

        return persistenceProvider.CountJobRunsAsync(scoped, cap, cancellationToken);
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

        return jobIds.Count == 0
            ? Task.FromResult<IReadOnlySet<Guid>>(new HashSet<Guid>())
            : persistenceProvider.GetLiveJobIdsAsync(jobIds, scoped, cancellationToken);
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

        return correlationIds.Count == 0
            ? Task.FromResult<IReadOnlySet<string>>(new HashSet<string>(StringComparer.Ordinal))
            : persistenceProvider.GetLiveCorrelationIdsAsync(correlationIds, scoped, cancellationToken);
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

        return persistenceProvider.FindKeyedJobAsync(scope, key, cancellationToken);
    }
}
