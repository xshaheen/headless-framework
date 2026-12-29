// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Jobs;

// The reads behind IJobInspector that the dashboard reads do not cover, and payload erasure. Each is a default method
// so a provider written before them keeps compiling and fails loud when one is called.
public partial interface IJobPersistenceProvider
{
    #region Inspection and payload erasure

    /// <summary>Returns the identifiers among <paramref name="jobIds"/> whose run is pending, claimed, or running.</summary>
    Task<IReadOnlySet<Guid>> GetLiveJobIdsAsync(
        IReadOnlyCollection<Guid> jobIds,
        JobTenantFilter tenant,
        CancellationToken cancellationToken = default
    )
    {
        throw new NotSupportedException($"{GetType().Name} does not support Jobs inspection reads.");
    }

    /// <summary>
    /// Returns the correlation ids among <paramref name="correlationIds"/>, compared ordinally, that a pending, claimed,
    /// or running run carries.
    /// </summary>
    Task<IReadOnlySet<string>> GetLiveCorrelationIdsAsync(
        IReadOnlyCollection<string> correlationIds,
        JobTenantFilter tenant,
        CancellationToken cancellationToken = default
    )
    {
        throw new NotSupportedException($"{GetType().Name} does not support Jobs inspection reads.");
    }

    /// <summary>Returns the current generation of a keyed job, or <see langword="null"/>.</summary>
    Task<KeyedJobSnapshot?> FindKeyedJobAsync(
        JobKeyScope scope,
        JobKey key,
        CancellationToken cancellationToken = default
    )
    {
        throw new NotSupportedException($"{GetType().Name} does not support Jobs inspection reads.");
    }

    /// <summary>
    /// Erases one batch of the payloads <paramref name="query"/> selects, as
    /// <see cref="IJobScheduler.ErasePayloadsAsync"/> defines them. The caller has already resolved
    /// <see cref="JobPayloadErasureQuery.Tenant"/> against the ambient tenant.
    /// </summary>
    Task<JobPayloadErasureResult> EraseJobPayloadsAsync(
        JobPayloadErasureQuery query,
        CancellationToken cancellationToken = default
    )
    {
        throw new NotSupportedException($"{GetType().Name} does not support Jobs payload erasure.");
    }

    #endregion
}
