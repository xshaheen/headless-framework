// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text.Json;

namespace Headless.Jobs;

/// <summary>
/// The Jobs reads a dashboard module needs to reach the store, scheduler, and function registry <c>AddHeadlessJobs</c>
/// configured. <see cref="IJobsDashboardWriter"/> holds every call that changes state.
/// </summary>
/// <remarks>
/// <c>AddHeadlessJobs</c> registers one backend per host as both this and <see cref="IJobsDashboardWriter"/>. Every
/// member delegates to the host's persistence provider, scheduler, function registry, or node membership; none keeps
/// state of its own.
/// </remarks>
internal interface IJobsDashboardReader
{
    /// <summary>Gets the zone a cron job with no zone of its own fires in.</summary>
    TimeZoneInfo SchedulerTimeZone { get; }

    /// <summary>
    /// Gets how long after it was due a run may start before it counts as late: the fallback interval, the longest a
    /// due run waits for a node to claim it when no wake-up reaches the scheduler.
    /// </summary>
    TimeSpan LateAfter { get; }

    /// <summary>
    /// Returns the id of a time job, cron job, or cron occurrence row the job managers handed to a notification, or
    /// <see langword="null"/> for any other object.
    /// </summary>
    Guid? RowIdOf(object row);

    /// <summary>Gets the functions this host registers, ordered by name.</summary>
    IReadOnlyList<JobsDashboardFunction> Functions { get; }

    Task<JobRunPage> ListRunsAsync(
        JobRunQuery query,
        JobRunCursor? after,
        int pageSize,
        CancellationToken cancellationToken
    );

    Task<JobRunCount> CountRunsAsync(JobRunQuery query, CancellationToken cancellationToken);

    /// <summary>
    /// Returns at most <paramref name="limit"/> runs that carry the correlation id, oldest first, matched ordinally.
    /// </summary>
    Task<IReadOnlyList<JobCorrelatedRun>> ReadRunsByCorrelationAsync(
        string correlationId,
        int limit,
        CancellationToken cancellationToken
    );

    /// <summary>Returns the run, a time job or a cron occurrence, or <see langword="null"/> when none has the id.</summary>
    Task<JobRunSummary?> GetRunAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>Returns the runs of <paramref name="kind"/> matching <paramref name="ids"/>, keyed by identifier.</summary>
    Task<IReadOnlyDictionary<Guid, JobRunSummary>> GetRunsAsync(
        JobRunKind kind,
        IReadOnlyCollection<Guid> ids,
        CancellationToken cancellationToken
    );

    /// <summary>Returns the ids of a time job's children; empty for a cron occurrence or a job with none.</summary>
    Task<IReadOnlyList<Guid>> GetChildIdsAsync(Guid timeJobId, CancellationToken cancellationToken);

    /// <summary>
    /// Returns a time job's children, read with the job in one store call; empty for a cron occurrence or a job with
    /// none.
    /// </summary>
    Task<IReadOnlyList<JobsChildRun>> GetChildrenAsync(Guid timeJobId, CancellationToken cancellationToken);

    /// <summary>Returns each branch of the fan-out join <paramref name="joinId"/>; empty for any other row.</summary>
    Task<IReadOnlyList<JobJoinBranch>> GetJoinBranchesAsync(Guid joinId, CancellationToken cancellationToken);

    /// <summary>Returns the workflow instance's current status, or <see langword="null"/> when no instance exists.</summary>
    Task<JobWorkflowStatus?> GetWorkflowStatusAsync(Guid workflowId, CancellationToken cancellationToken);

    /// <summary>Returns the full durable workflow summary, or <see langword="null"/> when no instance exists.</summary>
    Task<JobWorkflowRun?> GetWorkflowAsync(Guid workflowId, CancellationToken cancellationToken);

    /// <summary>Lists persisted workflow instances newest first with keyset pagination.</summary>
    Task<IReadOnlyList<JobWorkflowListItem>> ListWorkflowsAsync(
        JobWorkflowStatus? status,
        int limit,
        DateTimeOffset? afterCreatedAt,
        Guid? afterId,
        CancellationToken cancellationToken
    );

    /// <summary>Counts workflow instances currently in <paramref name="status"/>, capped at <paramref name="cap"/>.</summary>
    Task<JobRunCount> CountWorkflowsByStatusAsync(
        JobWorkflowStatus status,
        int cap,
        CancellationToken cancellationToken
    );

    /// <summary>Lists compensation descriptors and linked undo job status for one workflow without payloads.</summary>
    Task<IReadOnlyList<JobWorkflowCompensationItem>> GetWorkflowCompensationsAsync(
        Guid workflowId,
        bool failedOnly,
        int limit,
        Guid? afterStepId,
        int? afterOrdinal,
        CancellationToken cancellationToken
    );

    /// <summary>Lists append-only workflow lifecycle events in ascending revision order.</summary>
    Task<IReadOnlyList<JobWorkflowEvent>?> GetWorkflowEventsAsync(
        Guid workflowId,
        long? afterRevision,
        int limit,
        CancellationToken cancellationToken
    );

    /// <summary>
    /// Returns active unmatched early signal replies, newest first, up to <paramref name="limit"/>, starting strictly
    /// after <paramref name="after"/> when supplied, without payloads.
    /// </summary>
    Task<IReadOnlyList<JobUnmatchedSignalReply>> GetUnmatchedSignalRepliesAsync(
        int limit,
        JobUnmatchedSignalCursor? after,
        CancellationToken cancellationToken
    );

    Task<IReadOnlyList<JobAttemptEntity>> GetAttemptsAsync(
        JobRunKind kind,
        Guid id,
        CancellationToken cancellationToken
    );

    /// <summary>Returns a run's stored request as JSON, or why it cannot be read; <see langword="null"/> when it has none.</summary>
    Task<JobsDashboardRequest?> GetRequestAsync(JobRunKind kind, Guid id, CancellationToken cancellationToken);

    Task<IReadOnlyList<JobFailureGroup>> GetFailureGroupsAsync(
        DateTimeOffset recentSince,
        CancellationToken cancellationToken
    );

    Task<JobOverviewFigures> GetOverviewFiguresAsync(DateTimeOffset now, CancellationToken cancellationToken);

    Task<IReadOnlyList<JobFunctionStats>> GetFunctionStatsAsync(
        DateTimeOffset since,
        CancellationToken cancellationToken
    );

    Task<CronJobEntity?> GetCronJobAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>Returns whether a workflow the definition started is still unfinished.</summary>
    Task<bool> HasUnfinishedRecurringWorkflowAsync(Guid cronJobId, CancellationToken cancellationToken);

    /// <summary>Returns the cron jobs matching <paramref name="ids"/>, keyed by identifier.</summary>
    Task<IReadOnlyDictionary<Guid, CronJobEntity>> GetCronJobsByIdsAsync(
        IReadOnlyCollection<Guid> ids,
        CancellationToken cancellationToken
    );

    Task<IReadOnlyList<CronJobEntity>> GetCronJobsAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Returns each cron job's last run by cron job id, in one store read; a cron job that never ran has no entry.
    /// </summary>
    Task<IReadOnlyDictionary<Guid, CronJobLastRun>> GetCronJobLastRunsAsync(CancellationToken cancellationToken);

    /// <summary>Previews a stored or draft schedule in the zone the scheduler would use for it.</summary>
    CronSchedulePreview Preview(string expression, string? timeZoneId, DateTimeOffset fromUtc, int count);

    /// <summary>Returns every schedule policy with what references it, ordered by name.</summary>
    Task<IReadOnlyList<JobsDashboardSchedulePolicy>> GetSchedulePoliciesAsync(CancellationToken cancellationToken);

    /// <summary>The policy calendars of one request, which reads the stored policies at most once.</summary>
    ScheduleCalendars CreateScheduleCalendars();

    /// <summary>
    /// Previews a schedule under a schedule policy, excluded instants included. A policy that is missing or cannot be
    /// read on this host yields an invalid preview.
    /// </summary>
    Task<CronSchedulePreview> PreviewAsync(
        string expression,
        string? timeZoneId,
        DateTimeOffset fromUtc,
        int count,
        ScheduleCalendars calendars,
        string? schedulePolicyName,
        CancellationToken cancellationToken
    );

    /// <summary>
    /// Returns the live nodes and the functions each one's run filter claims. Without node membership this host is
    /// the only node.
    /// </summary>
    Task<IReadOnlyList<JobsDashboardNode>> GetNodesAsync(CancellationToken cancellationToken);

    Task<DateTimeOffset?> GetLatestChangeMarkerAsync(CancellationToken cancellationToken);

    Task<JobChangeCursor> GetChangeStartCursorAsync(CancellationToken cancellationToken);

    Task<JobChangePage> ReadChangesAsync(
        JobChangeCursor cursor,
        int pageSize,
        TimeSpan overlapWindow,
        CancellationToken cancellationToken
    );

    Task<JobRunCount> CountOperationScopeAsync(JobOperationScope scope, int cap, CancellationToken cancellationToken);

    Task<JobOperationChunk> ReadOperationScopeAsync(
        JobOperationScope scope,
        JobOperationCursor? after,
        int chunkSize,
        CancellationToken cancellationToken
    );

    /// <summary>Counts per status the runs <paramref name="query"/> matches in each bucket, by scheduled time.</summary>
    Task<IReadOnlyList<JobRunBucket>> CountRunsByBucketAsync(
        JobRunQuery query,
        IReadOnlyList<DateTimeOffset> boundaries,
        CancellationToken cancellationToken
    );

    /// <summary>Counts the running runs per owner tag, as <see cref="JobsDashboardNode.Owner"/> names a node.</summary>
    Task<IReadOnlyDictionary<string, JobRunCount>> CountRunningByOwnerAsync(CancellationToken cancellationToken);
}

/// <summary>A registered function as the dashboard shows it.</summary>
internal sealed record JobsDashboardFunction(
    string Name,
    string ContractVersion,
    JobPriority Priority,
    int MaxConcurrency,
    string? RequestType,
    string? CronExpression,
    long? TimeoutMilliseconds = null,
    JsonElement? RequestSchema = null,
    JsonElement? RequestExample = null
);

/// <summary>A live node and the functions its run filter claims, or <see langword="null"/> when it published none.</summary>
/// <param name="Owner">The owner tag the node stamps on the rows it claims.</param>
/// <param name="IsLocal">Whether the node is this host, the one serving the request.</param>
/// <param name="MaxConcurrency">The node's host max concurrency, or <see langword="null"/> when it published none.</param>
/// <param name="LastHeartbeatAt">
/// The store-clock time of the node's latest accepted heartbeat, or <see langword="null"/> without node membership.
/// </param>
internal sealed record JobsDashboardNode(
    string Identity,
    string State,
    string? Role,
    IReadOnlyList<string>? ClaimedFunctions,
    string Owner,
    bool IsLocal,
    int? MaxConcurrency,
    DateTimeOffset? LastHeartbeatAt
);

/// <summary>A run's stored request: its JSON, and why the host cannot bind it, when it cannot.</summary>
internal sealed record JobsDashboardRequest(string Json, string? Unsupported);

/// <summary>The fields the dashboard shows for a child of a time job.</summary>
internal sealed record JobsChildRun(Guid Id, string Function, JobStatus Status, string? TraceParent);
