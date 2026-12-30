// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Globalization;
using Headless.Checks;

#pragma warning disable MA0048 // Topic file grouping IJobInspector with its filter, snapshot, and erasure shapes.

namespace Headless.Jobs;

/// <summary>Which tenant's runs a job read or payload erasure covers.</summary>
/// <remarks>
/// A tenant identifier is compared ordinally. Inside an ambient tenant scope only that tenant may be named: leaving the
/// filter unset selects it, and <see cref="Any"/>, <see cref="System"/>, or another tenant is refused.
/// </remarks>
public sealed record JobTenantFilter
{
    private JobTenantFilter(bool includeAll, string? tenantId)
    {
        IncludeAll = includeAll;
        TenantId = tenantId;
    }

    /// <summary>Gets the filter that covers every tenant and system scope.</summary>
    public static JobTenantFilter Any { get; } = new(includeAll: true, tenantId: null);

    /// <summary>Gets the filter that covers only system-scope runs, the runs that carry no tenant.</summary>
    public static JobTenantFilter System { get; } = new(includeAll: false, tenantId: null);

    /// <summary>Gets a value indicating whether the filter covers every tenant and system scope.</summary>
    public bool IncludeAll { get; }

    /// <summary>
    /// Gets the one tenant the filter covers, or <see langword="null"/> for <see cref="Any"/> and
    /// <see cref="System"/>.
    /// </summary>
    public string? TenantId { get; }

    /// <summary>Returns the filter that covers only the runs of <paramref name="tenantId"/>.</summary>
    /// <param name="tenantId">The tenant identifier.</param>
    /// <exception cref="ArgumentNullException"><paramref name="tenantId"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">
    /// <paramref name="tenantId"/> is blank, longer than <see cref="JobsTenancyOptions.TenantIdMaxLength"/>, or carries
    /// surrounding whitespace, a control character, or an unpaired surrogate. No job can be stored under such a value.
    /// </exception>
    public static JobTenantFilter Of(string tenantId)
    {
        Argument.IsNotNullOrWhiteSpace(tenantId);

        // Refused here, before a store sees it: a server rejects some of these mid-statement and compares others loosely.
        // Neither message prints the identifier.
        if (tenantId.Length > JobsTenancyOptions.TenantIdMaxLength)
        {
            throw new ArgumentException(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"The tenant identifier length ({tenantId.Length}) exceeds the maximum of {JobsTenancyOptions.TenantIdMaxLength}."
                ),
                nameof(tenantId)
            );
        }

        if (!JobContract.HasPortableCharacters(tenantId))
        {
            throw new ArgumentException(
                "A tenant identifier cannot carry surrounding whitespace, control characters, or invalid Unicode.",
                nameof(tenantId)
            );
        }

        return new(includeAll: false, tenantId);
    }

    internal bool Matches(string? tenantId) =>
        IncludeAll || string.Equals(TenantId, tenantId, StringComparison.Ordinal);
}

/// <summary>The current generation of one keyed job, as <see cref="IJobInspector.FindByBusinessKeyAsync"/> returns it.</summary>
/// <remarks>This record grows by <see langword="init"/> members.</remarks>
public sealed record KeyedJobSnapshot
{
    /// <summary>Gets the time job identifier of the current generation.</summary>
    public required Guid RunId { get; init; }

    /// <summary>Gets the job function the key is scoped to.</summary>
    public required string Function { get; init; }

    /// <summary>Gets the payload contract version the run carries.</summary>
    public string? ContractVersion { get; init; }

    /// <summary>Gets the business key.</summary>
    public required string BusinessKey { get; init; }

    /// <summary>Gets the generation, the value a keyed cancel or replace expects.</summary>
    public required long Generation { get; init; }

    /// <summary>Gets the run's status, which may be terminal.</summary>
    public required JobStatus Status { get; init; }

    /// <summary>Gets when the run is due (UTC), or <see langword="null"/> when it has no scheduled time.</summary>
    public DateTimeOffset? ScheduledAt { get; init; }

    /// <summary>Gets when the run's last execution ended, or <see langword="null"/>.</summary>
    public DateTimeOffset? ExecutedAt { get; init; }

    /// <summary>Gets the run's tenant, or <see langword="null"/> for system scope.</summary>
    public string? TenantId { get; init; }

    /// <summary>Gets a value indicating whether cancellation of the run was requested.</summary>
    public bool CancelRequested { get; init; }
}

/// <summary>
/// Which stored payloads <see cref="IJobScheduler.ErasePayloadsAsync"/> erases. Each filter that is set narrows the
/// selection; with none set, every eligible payload of the resolved tenant scope is selected.
/// </summary>
/// <remarks>This record grows by <see langword="init"/> members.</remarks>
public sealed record JobPayloadErasureQuery
{
    /// <summary>The batch size a query uses when it sets none.</summary>
    public const int DefaultBatchSize = 1_000;

    /// <summary>The largest batch size one call accepts.</summary>
    public const int MaxBatchSize = 4_000;

    /// <summary>
    /// Gets the tenant whose payloads to erase. <see langword="null"/> selects the ambient tenant inside a tenant
    /// scope, and <see cref="JobTenantFilter.Any"/> outside one.
    /// </summary>
    public JobTenantFilter? Tenant { get; init; }

    /// <summary>
    /// Gets the exclusive upper bound of when the owner finished (UTC): a standalone job's execution end, or its last
    /// update when it never executed; a workflow's completion; a signal reply's arrival.
    /// </summary>
    public DateTimeOffset? CompletedBefore { get; init; }

    /// <summary>
    /// Gets the correlation id a job must carry, compared ordinally. A reply no workflow wait owns carries none, so
    /// setting this leaves such replies in place.
    /// </summary>
    public string? CorrelationId { get; init; }

    /// <summary>
    /// Gets the time-job or workflow identifiers to erase; <see langword="null"/> for no restriction, and an empty set
    /// for nothing. A workflow identifier covers all its jobs; a member's identifier covers that member only.
    /// </summary>
    public IReadOnlyCollection<Guid>? JobIds { get; init; }

    /// <summary>
    /// Gets the most jobs and signal replies one call erases, from 1 to <see cref="MaxBatchSize"/>. One job counts
    /// once however many stored values it owns.
    /// </summary>
    public int BatchSize { get; init; } = DefaultBatchSize;
}

/// <summary>What one <see cref="IJobScheduler.ErasePayloadsAsync"/> call erased.</summary>
/// <remarks>This record grows by <see langword="init"/> members.</remarks>
public sealed record JobPayloadErasureResult
{
    /// <summary>Gets the number of time jobs whose request payload was cleared.</summary>
    public int TimeJobRequestsErased { get; init; }

    /// <summary>Gets the number of stored job values deleted: step results and checkpoints.</summary>
    public int JobValuesDeleted { get; init; }

    /// <summary>Gets the number of workflow compensation requests cleared.</summary>
    public int CompensationRequestsErased { get; init; }

    /// <summary>Gets the number of signal reply payloads erased.</summary>
    public int SignalPayloadsErased { get; init; }

    /// <summary>
    /// Gets a value indicating whether eligible payloads remain. Call again with the same query until this is
    /// <see langword="false"/>.
    /// </summary>
    public bool HasMore { get; init; }

    /// <summary>Gets the total number of payloads erased, across every surface.</summary>
    public int TotalAffected =>
        TimeJobRequestsErased + JobValuesDeleted + CompensationRequestsErased + SignalPayloadsErased;
}

/// <summary>Reads job runs. Every member is read-only.</summary>
/// <remarks>
/// <para>
/// Inside an ambient tenant scope every read covers that tenant only. Leaving a tenant filter unset selects it, and a
/// read that names another tenant, system scope, or <see cref="JobTenantFilter.Any"/> throws
/// <see cref="InvalidOperationException"/>. Outside a tenant scope an unset filter covers every tenant. This is
/// stricter than the scheduler's control operations and does not depend on <c>RejectCrossTenantEnqueue()</c>.
/// </para>
/// <para>
/// The injected inspector reads committed state. <c>unit.JobInspector</c> reads through the unit's transaction, so it
/// also sees the jobs that unit has written.
/// </para>
/// </remarks>
public interface IJobInspector
{
    /// <summary>Returns the run with <paramref name="id"/>, a time job or a cron occurrence.</summary>
    /// <param name="id">The run identifier.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The run, or <see langword="null"/> when it does not exist or belongs to another tenant scope.</returns>
    Task<JobRunSummary?> GetRunAsync(Guid id, CancellationToken cancellationToken = default);

    /// <summary>Returns one page of runs.</summary>
    /// <param name="query">The filters and order.</param>
    /// <param name="after">The previous page's cursor, or <see langword="null"/> for the first page.</param>
    /// <param name="pageSize">The most runs to return.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <exception cref="ArgumentException">
    /// <paramref name="after"/> was read with another sort, filter, or tenant than this call.
    /// </exception>
    /// <exception cref="InvalidOperationException">The query's tenant is refused by the ambient tenant.</exception>
    Task<JobRunPage> ListRunsAsync(
        JobRunQuery query,
        JobRunCursor? after = null,
        int pageSize = 50,
        CancellationToken cancellationToken = default
    );

    /// <summary>Counts the runs <paramref name="query"/> matches, stopping at <paramref name="cap"/>.</summary>
    /// <param name="query">The filters.</param>
    /// <param name="cap">The count to stop at.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <exception cref="InvalidOperationException">The query's tenant is refused by the ambient tenant.</exception>
    Task<JobRunCount> CountRunsAsync(
        JobRunQuery query,
        int cap = JobRunCount.DefaultCap,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Returns the identifiers among <paramref name="jobIds"/> whose run is still pending, claimed, or running, in the
    /// ambient tenant scope.
    /// </summary>
    /// <param name="jobIds">Time-job or cron-occurrence identifiers.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    Task<IReadOnlySet<Guid>> GetLiveJobIdsAsync(
        IReadOnlyCollection<Guid> jobIds,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Returns the identifiers among <paramref name="jobIds"/> whose run is still pending, claimed, or running.
    /// </summary>
    /// <param name="jobIds">Time-job or cron-occurrence identifiers.</param>
    /// <param name="tenant">The tenant scope, or <see langword="null"/> for the ambient one.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <exception cref="InvalidOperationException"><paramref name="tenant"/> is refused by the ambient tenant.</exception>
    Task<IReadOnlySet<Guid>> GetLiveJobIdsAsync(
        IReadOnlyCollection<Guid> jobIds,
        JobTenantFilter? tenant,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Returns the correlation ids among <paramref name="correlationIds"/> that at least one pending, claimed, or
    /// running run carries, in the ambient tenant scope. Ids are compared ordinally.
    /// </summary>
    /// <param name="correlationIds">The correlation ids to probe.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    Task<IReadOnlySet<string>> GetLiveCorrelationIdsAsync(
        IReadOnlyCollection<string> correlationIds,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Returns the correlation ids among <paramref name="correlationIds"/> that at least one pending, claimed, or
    /// running run carries. Ids are compared ordinally.
    /// </summary>
    /// <param name="correlationIds">The correlation ids to probe.</param>
    /// <param name="tenant">The tenant scope, or <see langword="null"/> for the ambient one.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <exception cref="InvalidOperationException"><paramref name="tenant"/> is refused by the ambient tenant.</exception>
    Task<IReadOnlySet<string>> GetLiveCorrelationIdsAsync(
        IReadOnlyCollection<string> correlationIds,
        JobTenantFilter? tenant,
        CancellationToken cancellationToken = default
    );

    /// <summary>Returns the schedule policy with <paramref name="name"/>.</summary>
    /// <param name="name">The policy name.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The policy, or <see langword="null"/> when no policy has the name.</returns>
    /// <remarks>Policies are shared by every tenant.</remarks>
    Task<SchedulePolicy?> GetSchedulePolicyAsync(string name, CancellationToken cancellationToken = default);

    /// <summary>Returns every schedule policy, ordered by name.</summary>
    /// <param name="cancellationToken">The cancellation token.</param>
    Task<IReadOnlyList<SchedulePolicy>> ListSchedulePoliciesAsync(CancellationToken cancellationToken = default);

    /// <summary>Returns the current generation of the keyed job with <paramref name="key"/>, terminal or not.</summary>
    /// <param name="scope">The function and tenant the key is unique in.</param>
    /// <param name="key">The business key.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The current generation, or <see langword="null"/> when no retained job has the key.</returns>
    /// <exception cref="InvalidOperationException">
    /// An ambient tenant is present and <paramref name="scope"/> names system scope or another tenant.
    /// </exception>
    Task<KeyedJobSnapshot?> FindByBusinessKeyAsync(
        JobKeyScope scope,
        JobKey key,
        CancellationToken cancellationToken = default
    );
}
