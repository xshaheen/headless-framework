// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Globalization;
using Headless.Caching;
using Headless.Fencing;
using Headless.Jobs.Internal;
using Headless.Sql;
using Microsoft.Extensions.Logging;

namespace Headless.Jobs;

/// <summary>
/// The durable job store on a relational database. One implementation serves every engine: the dialect renders what
/// differs, and the table descriptors name everything.
/// </summary>
internal sealed partial class RelationalJobPersistenceProvider(
    RelationalJobsStorage storage,
    TimeProvider timeProvider,
    IGuidGenerator guidGenerator,
    IJobsOwnerIdentity ownerIdentity,
    SchedulerOptionsBuilder optionsBuilder,
    ILogger<RelationalJobPersistenceProvider> logger,
    ICache? cache = null,
    JobsRunFilter? runFilter = null,
    JobsClusterConcurrency? clusterConcurrency = null,
    JobsMetrics? metrics = null
) : IJobPersistenceProvider, IJobImmediateAdmission, ICoordinatedJobWriter
{
    // Feature-namespaced so the entry never collides with another feature's key in a shared cache.
    private const string _CronExpressionsKey = "expressions";
    private static readonly CacheEntry<string, CronJobEntity[]> _CronCache = new("jobs:cron");

    private readonly JobsSqlRunner _runner = new(storage);
    private readonly JobsMetrics _metrics = metrics ?? JobsMetrics.Default;

    private string ClaimStrategyTag =>
        Tables.IsPostgreSql ? JobsMetrics.ClaimStrategyPostgreSql
        : Tables.IsSqlServer ? JobsMetrics.ClaimStrategySqlServer
        : JobsMetrics.ClaimStrategySqlite;

    private JobsRelationalTables Tables => storage.Tables;

    private ISqlDialect Dialect => storage.Dialect;

    /// <summary>Which functions this host claims. A claimed root's in-tree descendants are never filtered.</summary>
    internal JobsRunFilter RunFilter { get; } = runFilter ?? JobsRunFilter.All;

    /// <summary>The cluster-wide concurrency limits a claim honors.</summary>
    internal JobsClusterConcurrency ClusterConcurrency { get; } = clusterConcurrency ?? JobsClusterConcurrency.None;

    private TimeSpan LeaseDuration => optionsBuilder.LeaseDuration;

    private TimeSpan LeaseRenewalInterval => optionsBuilder.ResolveLeaseRenewalInterval();

    private TimeSpan WorkflowCancellationGrace => optionsBuilder.WorkflowCancellationGrace;

    private int MaxChainDepth => optionsBuilder.MaxChainDepth;

    // SQLite runs inside this host's process, so its clock is the host's. Reading the registered one keeps these
    // instants in the same domain as the other app-clock values the store compares them with.
    private async ValueTask<DateTimeOffset> _StoreNowAsync(JobsSession session, CancellationToken cancellationToken)
    {
        return Tables.IsSqlite
            ? timeProvider.GetUtcNow()
            : await session.GetStatementUtcNowAsync(cancellationToken).ConfigureAwait(false);
    }

    // The instant a SQLite statement binds wherever a server statement would read its own clock to judge a column the
    // provider stamped from the registered one; null on a server, whose statement clock stamped the column.
    private DateTimeOffset? _SqliteStoreNow()
    {
        return Tables.IsSqlite ? timeProvider.GetUtcNow() : null;
    }

    // Writes on a row this node already claimed fence on the caller's claim owner. Only writes that extend or start
    // ownership also need the live identity to still be that owner.
    private bool _IsLiveOwner(string claimOwner)
    {
        return ownerIdentity.TryGetStampOwner(out var liveOwner)
            && string.Equals(liveOwner, claimOwner, StringComparison.Ordinal);
    }

    private static bool _StartsExecution(JobExecutionState state)
    {
        return state.PropertiesToUpdate.Contains(nameof(JobExecutionState.Status))
            && state.Status == JobStatus.InProgress;
    }

    // Status, run-condition, and lease-state values are inlined rather than bound: the claimable indexes are filtered on
    // them, and a planner cannot match a filtered index against a parameter.
    private static string _Literal<TEnum>(TEnum value)
        where TEnum : struct, Enum
    {
        return JobsEnumText<TEnum>.Literal(value);
    }

    private static string _LeaseStateLiteral(RowLeaseState state)
    {
        return ((short)state).ToString(CultureInfo.InvariantCulture);
    }

    private static string _RunConditionList(params RunCondition[] conditions)
    {
        return string.Join(", ", conditions.Select(_Literal));
    }

    private static readonly string _ActiveLease = _LeaseStateLiteral(RowLeaseState.Active);

    // The run conditions the parent-terminal claim gate holds a child back for.
    private static readonly string _GatedRunConditions = _RunConditionList(
        RunCondition.OnSuccess,
        RunCondition.OnFailure,
        RunCondition.OnCancelled,
        RunCondition.OnFailureOrCancelled,
        RunCondition.OnAnyCompletedStatus,
        RunCondition.OnDecision
    );

    // The workflow wait and signal steps of the writes in this class.
    private partial Task<int?> _TryUpdateWorkflowStepWithWaitArmingAsync(
        JobExecutionState state,
        FencedRow<Guid> row,
        JobAttemptEnd? endedAttempt,
        bool needsValues,
        CancellationToken cancellationToken
    );

    private partial Task _PreLockCancellationSubtreeAsync(
        JobsSession session,
        Guid[] rootJobIds,
        CancellationToken cancellationToken
    );

    private partial Task<DateTimeOffset?> _ArmMatchingWaitsAsync(
        JobsSession session,
        Guid[] waitIds,
        IReadOnlyCollection<Guid>? additionalClosingSkippedIds,
        IReadOnlyCollection<Guid>? directCloseJobIds,
        CancellationToken cancellationToken
    );

    private partial Task<PreparedStrandedWorkflowWaits?> _PrepareStrandedWorkflowWaitsAsync(
        JobsSession session,
        CancellationToken cancellationToken
    );

    private partial Task _CompleteStrandedWorkflowWaitsAsync(
        JobsSession session,
        PreparedStrandedWorkflowWaits? prepared,
        IReadOnlyCollection<Guid>? deferredSkippedIds,
        IReadOnlyCollection<Guid>? directCloseJobIds,
        CancellationToken cancellationToken
    );

    private partial Task _CloseSignalKeysForJobsAsync(
        JobsSession session,
        IReadOnlyCollection<Guid> jobIds,
        CancellationToken cancellationToken
    );

    private partial Task _CloseSignalKeysForClosingSkippedRowsAsync(
        JobsSession session,
        IReadOnlyCollection<Guid> skippedJobIds,
        CancellationToken cancellationToken
    );

    private partial Task _DetachSignalKeysForDeletedWorkflowsAsync(
        JobsSession session,
        Guid[] workflowIds,
        CancellationToken cancellationToken
    );

    /// <summary>The signal keys a reclaim locks before its row writes and closes after them.</summary>
    private abstract class PreparedStrandedWorkflowWaits;
}

internal static partial class RelationalJobPersistenceProviderLog
{
    [LoggerMessage(
        EventId = 3000,
        EventName = "CronExpressionsCacheInvalidationFailed",
        Level = LogLevel.Warning,
        Message = "Cron-expressions cache invalidation failed for key '{Key}'; stale cron expressions may be served "
            + "until the cache entry's TTL elapses. Cache is fail-open and the database remains authoritative."
    )]
    public static partial void CronExpressionsCacheInvalidationFailed(
        this ILogger logger,
        Exception exception,
        string key
    );

    [LoggerMessage(
        EventId = 3001,
        EventName = "TimeJobTreeDeleteConflictRetry",
        Level = LogLevel.Debug,
        Message = "A time-job tree delete lost a race with a concurrent writer and runs again (attempt {Attempt})."
    )]
    public static partial void TimeJobTreeDeleteConflictRetry(this ILogger logger, Exception exception, int attempt);
}
