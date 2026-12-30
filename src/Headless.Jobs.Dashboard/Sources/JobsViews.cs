// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Dashboard;

namespace Headless.Jobs;

/// <summary>The object kinds the Jobs module shows, and how its rows read as the shell's objects and changes.</summary>
internal static class JobsViews
{
    /// <summary>A time job or a cron occurrence; its stream topic is <c>jobs.run</c>.</summary>
    public const string RunKind = "run";

    /// <summary>A cron job definition.</summary>
    public const string CronJobKind = "cron-job";

    public const string SchedulePolicyKind = "schedule-policy";
    public const string NodeKind = "node";

    /// <summary>A registered function, identified by its name.</summary>
    public const string FunctionKind = "function";

    /// <summary>A durable workflow instance, identified by its GUID.</summary>
    public const string WorkflowKind = "workflow";

    /// <summary>
    /// The stored occurrences of one cron job, identified by the cron job's id; its stream topic is
    /// <c>jobs.cron-occurrences</c>. Only a removal is published for it: deleting a cron job deletes every occurrence it
    /// stored, which can be any number, so one change names the cron job and each run list drops that cron job's rows.
    /// </summary>
    public const string CronOccurrencesKind = "cron-occurrences";

    /// <summary>The version a removal carries: above any marker, so no earlier change of the row follows it.</summary>
    public const string RemovedVersion = "9223372036854775807";

    public static ObjectRef Ref(string moduleId, string kind, string id) =>
        new()
        {
            Module = moduleId,
            Kind = kind,
            Id = id,
        };

    public static DashboardObject ToObject(string moduleId, JobRunSummary run) =>
        new()
        {
            Target = Ref(moduleId, RunKind, run.Id.ToString()),
            Title = run.Function,
            Status = run.Status.ToString(),
            TraceId = TraceIdOf(run.TraceParent),
        };

    public static DashboardObject ToObject(string moduleId, JobsChildRun child) =>
        new()
        {
            Target = Ref(moduleId, RunKind, child.Id.ToString()),
            Title = child.Function,
            Status = child.Status.ToString(),
            TraceId = TraceIdOf(child.TraceParent),
        };

    public static DashboardObject ToObject(string moduleId, CronJobEntity cronJob) =>
        new()
        {
            Target = Ref(moduleId, CronJobKind, cronJob.Id.ToString()),
            Title = string.IsNullOrWhiteSpace(cronJob.Description)
                ? $"{cronJob.Function} ({cronJob.Expression})"
                : cronJob.Description,
            Status = cronJob.IsPaused ? "Paused" : "Active",
        };

    public static DashboardChange Change(string moduleId, JobRunSummary run, bool affectsAttention) =>
        new()
        {
            Target = Ref(moduleId, RunKind, run.Id.ToString()),
            Version = run.ChangedAt.UtcTicks.ToString(CultureInfo.InvariantCulture),
            Projection = JsonSerializer.SerializeToElement(
                JobsRunView.From(run),
                JobsDashboardJsonContext.Default.JobsRunView
            ),
            AffectsAttention = affectsAttention,
        };

    public static DashboardChange Change(string moduleId, CronJobEntity cronJob, CronSchedulePreview? preview) =>
        new()
        {
            Target = Ref(moduleId, CronJobKind, cronJob.Id.ToString()),
            Version = cronJob.ChangedAt.UtcTicks.ToString(CultureInfo.InvariantCulture),
            Projection = JsonSerializer.SerializeToElement(
                // No next fires and no last run: a change of the definition leaves the fields a view already holds
                // intact.
                JobsCronJobView.From(cronJob, preview, nextFires: null, lastRun: null),
                JobsDashboardJsonContext.Default.JobsCronJobView
            ),
            // A paused cron job and a resumed one change what Needs you shows about its function.
            AffectsAttention = true,
        };

    public static DashboardChange Change(string moduleId, JobWorkflowRun workflow) =>
        new()
        {
            Target = Ref(moduleId, WorkflowKind, workflow.Id.ToString("D")),
            Version = workflow.Revision.ToString(CultureInfo.InvariantCulture),
            Projection = JsonSerializer.SerializeToElement(
                JobsWorkflowListItemView.From(workflow),
                JobsDashboardJsonContext.Default.JobsWorkflowListItemView
            ),
            AffectsAttention = true,
        };

    /// <summary>
    /// Reads a changed row back for its projection, or returns <see langword="null"/> when the row is gone.
    /// </summary>
    public static async Task<DashboardChange?> ReadBackAsync(
        IJobsDashboardReader reader,
        TimeProvider timeProvider,
        string moduleId,
        JobChangeKind kind,
        Guid id,
        bool affectsAttention,
        CancellationToken cancellationToken
    )
    {
        if (kind == JobChangeKind.Workflow)
        {
            var workflow = await reader.GetWorkflowAsync(id, cancellationToken).ConfigureAwait(false);
            return workflow is null ? null : Change(moduleId, workflow);
        }

        if (kind == JobChangeKind.CronJob)
        {
            var cronJob = await reader.GetCronJobAsync(id, cancellationToken).ConfigureAwait(false);

            if (cronJob is null)
            {
                return null;
            }

            var preview = await reader
                .PreviewAsync(
                    cronJob.Expression,
                    cronJob.TimeZoneId,
                    timeProvider.GetUtcNow(),
                    count: 1,
                    reader.CreateScheduleCalendars(),
                    cronJob.SchedulePolicyName,
                    cancellationToken
                )
                .ConfigureAwait(false);

            return Change(moduleId, cronJob, preview);
        }

        var run = await reader.GetRunAsync(id, cancellationToken).ConfigureAwait(false);

        return run is null ? null : Change(moduleId, run, affectsAttention);
    }

    /// <summary>A run's status in words, as the Runs view writes it in lower case: <c>in progress</c>, <c>failed</c>.</summary>
    public static string StatusWords(JobStatus status) =>
        status switch
        {
            JobStatus.InProgress => "in progress",
            JobStatus.DueDone => "succeeded late",
            _ => status.ToString().ToLowerInvariant(),
        };

    /// <summary>
    /// The state role the Runs view paints a run's status in, for a schedule strip tick: <c>sched</c>, <c>enq</c>,
    /// <c>proc</c>, <c>ok</c>, <c>fail</c>, or <c>off</c>.
    /// </summary>
    public static string StatusTone(JobStatus status) =>
        status switch
        {
            JobStatus.Idle => "sched",
            JobStatus.Queued => "enq",
            JobStatus.InProgress => "proc",
            JobStatus.Succeeded or JobStatus.DueDone => "ok",
            JobStatus.Failed => "fail",
            _ => "off",
        };

    /// <summary>The object kind a change of the given row kind targets.</summary>
    public static string KindOf(JobChangeKind kind) =>
        kind switch
        {
            JobChangeKind.CronJob => CronJobKind,
            JobChangeKind.Workflow => WorkflowKind,
            _ => RunKind,
        };

    /// <summary>A change that makes views refetch an object that is gone, so they show it no longer exists.</summary>
    public static DashboardChange Removed(string moduleId, string kind, Guid id) =>
        new()
        {
            Target = Ref(moduleId, kind, id.ToString()),
            Version = RemovedVersion,
            Projection = null,
            AffectsAttention = true,
        };

    /// <summary>The trace id of a W3C <c>traceparent</c>, or <see langword="null"/> when there is none.</summary>
    public static string? TraceIdOf(string? traceParent)
    {
        // version "-" 32 hex trace id "-" 16 hex span id "-" flags
        if (traceParent is not { Length: >= 55 } || traceParent[2] != '-' || traceParent[35] != '-')
        {
            return null;
        }

        var traceId = traceParent.Substring(3, 32);

        return traceId.All(char.IsAsciiHexDigit) && traceId.Any(static c => c != '0') ? traceId : null;
    }

    /// <summary>
    /// The type, message, and stack of a stored exception. The executor stores a failure as JSON (the outer type and
    /// message, then its frames and every inner exception), so the operator reads text instead of the stored JSON; a
    /// reason the store wrote itself (lease lapsed, node not alive) or a cancellation message is plain text and reads
    /// as it is.
    /// </summary>
    public static (string? Type, string? Message, string? Stack) ReadException(string? stored)
    {
        if (string.IsNullOrEmpty(stored) || !stored.StartsWith('{', StringComparison.Ordinal))
        {
            return (null, stored, null);
        }

        try
        {
            var detail = JsonSerializer.Deserialize(
                stored,
                JobsExceptionJsonContext.Default.ExceptionDetailClassForSerialization
            );

            if (detail is null)
            {
                return (null, stored, null);
            }

            var stack = string.IsNullOrWhiteSpace(detail.StackTrace) ? null : detail.StackTrace.TrimEnd();

            return (detail.Type, detail.Message, stack);
        }
        catch (JsonException)
        {
            // Text that only starts like JSON is a plain message, shown as stored.
            return (null, stored, null);
        }
    }
}

/// <summary>A run as a list row, a stream change, and the inspector show it.</summary>
internal sealed record JobsRunView(
    Guid Id,
    JobRunKind Kind,
    string Function,
    string? ContractVersion,
    JobStatus Status,
    DateTimeOffset? ScheduledAt,
    DateTimeOffset CreatedAt,
    DateTimeOffset? ExecutedAt,
    long ElapsedMilliseconds,
    int RetryCount,
    string? Node,
    string? ExceptionType,
    string? ExceptionMessage,
    string? ExceptionStack,
    string? FailureFingerprint,
    string? SkippedReason,
    double? ProgressPercent,
    string? ProgressMessage,
    DateTimeOffset? ProgressUpdatedAt,
    int Retries,
    IReadOnlyList<double>? RetryDelaySeconds,
    string? CorrelationId,
    string? CausationId,
    string? TraceId,
    string? TenantId,
    string? Culture,
    string? UICulture,
    string? Description,
    Guid? CronJobId,
    Guid? ParentId,
    Guid? WorkflowId,
    Guid? WorkflowInstanceId,
    JobWorkflowStatus? WorkflowStatus,
    Guid? JoinId,
    JoinPolicy? JoinPolicy,
    string? DecisionPath,
    string? SelectedDecisionPath,
    string? SignalName,
    string? SignalOccurrence,
    DateTimeOffset? WaitArmedAt,
    DateTimeOffset? WaitDueAt,
    string? WaitOutcome,
    Guid? CompensationForStepId,
    int? CompensationOrdinal,
    int? CompensationRound,
    string? BusinessKey,
    bool CancelRequested,
    string? SchedulePolicyName,
    DateTimeOffset? RequestedScheduledAt,
    string Version
)
{
    public static JobsRunView From(JobRunSummary run)
    {
        var (type, message, stack) = JobsViews.ReadException(run.ExceptionMessage);
        var waitDueAt = JobContract.AuthoritativeWaitDeadline(
            run.WaitArmedAt,
            run.WaitTimeoutTicks,
            fallbackScheduledAt: null
        );

        return new(
            run.Id,
            run.Kind,
            run.Function,
            run.ContractVersion,
            run.Status,
            run.ScheduledAt,
            run.CreatedAt,
            run.ExecutedAt,
            run.ElapsedMilliseconds,
            run.RetryCount,
            run.OwnerId,
            type,
            message,
            stack,
            run.FailureFingerprint,
            run.SkippedReason,
            run.ProgressPercent,
            run.ProgressMessage,
            run.ProgressUpdatedAt,
            run.Retries,
            run.RetryDelays?.Select(static delay => delay.TotalSeconds).ToArray(),
            run.CorrelationId,
            run.CausationId,
            JobsViews.TraceIdOf(run.TraceParent),
            run.TenantId,
            run.Culture,
            run.UICulture,
            run.Description,
            run.CronJobId,
            run.ParentId,
            run.WorkflowId,
            run.WorkflowInstanceId,
            run.WorkflowStatus,
            run.JoinId,
            run.JoinPolicy,
            run.DecisionPath,
            run.SelectedDecisionPath,
            run.SignalName,
            run.SignalOccurrence,
            run.WaitArmedAt,
            waitDueAt,
            _WaitOutcomeOf(run),
            run.CompensationForStepId,
            run.CompensationOrdinal,
            run.CompensationRound,
            run.BusinessKey,
            run.CancelRequested,
            run.SchedulePolicyName,
            run.RequestedScheduledAt,
            run.ChangedAt.UtcTicks.ToString(CultureInfo.InvariantCulture)
        );
    }

    private static string? _WaitOutcomeOf(JobRunSummary run)
    {
        if (!JobContract.IsWorkflowWaitFunction(run.Function))
        {
            return null;
        }

        return run.Status switch
        {
            JobStatus.Succeeded or JobStatus.DueDone => "Delivered",
            JobStatus.Failed
                when string.Equals(
                    run.FailureFingerprint,
                    JobFailureFingerprints.WaitTimedOut,
                    StringComparison.Ordinal
                ) => "Timed out",
            JobStatus.Failed => "Failed",
            JobStatus.Cancelled => "Cancelled",
            JobStatus.Skipped => "Skipped",
            _ => run.WaitArmedAt is not null ? "Armed" : "Reserved",
        };
    }
}

/// <summary>A run with its chain children, as the run page shows it.</summary>
/// <remarks><see cref="Branches"/> is set only for a fan-out join: each branch of its group and where it stands.</remarks>
internal sealed record JobsRunDetail(
    JobsRunView Run,
    IReadOnlyList<Guid> Children,
    IReadOnlyList<JobsJoinBranchView>? Branches = null
);

/// <summary>One branch of a fan-out join's group.</summary>
internal sealed record JobsJoinBranchView(Guid Id, string Function, JobStatus Status);

/// <summary>
/// One page of runs and the next page's cursor; the first page also carries the count, capped at
/// <see cref="JobRunCount.DefaultCap"/>, and a later page leaves it out.
/// </summary>
internal sealed record JobsRunList(IReadOnlyList<JobsRunView> Items, int? Count, bool? CountCapped, string? NextCursor);

/// <summary>One attempt of a run: the node that ran it, when, and how it ended.</summary>
internal sealed record JobsAttemptView(
    int Number,
    string? Node,
    DateTimeOffset? StartedAt,
    DateTimeOffset? EndedAt,
    JobAttemptOutcome? Outcome,
    string? ExceptionType,
    string? ExceptionMessage,
    string? ExceptionStack,
    string? FailureFingerprint
)
{
    public static JobsAttemptView From(JobAttemptEntity attempt)
    {
        var (type, message, stack) = JobsViews.ReadException(attempt.ExceptionMessage);

        return new(
            attempt.Number,
            attempt.OwnerId,
            attempt.StartedAt,
            attempt.EndedAt,
            attempt.Outcome,
            type,
            message,
            stack,
            attempt.FailureFingerprint
        );
    }
}

internal sealed record JobsAttemptList(IReadOnlyList<JobsAttemptView> Items);

/// <summary>
/// A cron job as its list row and page show it; the next fires are filled on the page only, and the last run on the
/// list and the page, never in a stream change.
/// </summary>
/// <param name="NextFires">
/// The next scheduled fires; empty for a paused cron job or a list that did not ask for them, and
/// <see langword="null"/>, left out of the JSON, in a stream change so a change leaves the fires a view already holds.
/// </param>
/// <param name="LastRun">
/// The latest occurrence that started or ended; <see langword="null"/>, and left out of the JSON, for a cron job that
/// never ran and in a stream change, so a change leaves the last run a view already holds.
/// </param>
internal sealed record JobsCronJobView(
    Guid Id,
    string Function,
    string? Description,
    string Expression,
    string? Reading,
    string TimeZoneId,
    string? Culture,
    string? UICulture,
    bool IsPaused,
    bool DefinedInCode,
    bool StartsWorkflow,
    CronOverlapPolicy OnOverlap,
    int Retries,
    string? SchedulePolicyName,
    string? PolicyExclusion,
    DateTimeOffset NextDueAt,
    string? ValidationMessage,
    IReadOnlyList<DateTimeOffset>? NextFires,
    JobsCronLastRunView? LastRun,
    string Version
)
{
    public static JobsCronJobView From(
        CronJobEntity cronJob,
        CronSchedulePreview? preview,
        IReadOnlyList<DateTimeOffset>? nextFires,
        CronJobLastRun? lastRun
    ) =>
        new(
            cronJob.Id,
            cronJob.Function,
            cronJob.Description,
            cronJob.Expression,
            preview?.Reading,
            cronJob.TimeZoneId ?? string.Empty,
            cronJob.Culture,
            cronJob.UICulture,
            cronJob.IsPaused,
            JobsRules.IsDefinedInCode(cronJob),
            cronJob.WorkflowTemplate is not null,
            cronJob.OnOverlap,
            cronJob.Retries,
            cronJob.SchedulePolicyName,
            preview?.ExcludedNowReason,
            cronJob.NextDueAt,
            preview?.ValidationMessage,
            nextFires,
            lastRun is null ? null : JobsCronLastRunView.From(lastRun),
            cronJob.ChangedAt.UtcTicks.ToString(CultureInfo.InvariantCulture)
        );
}

/// <summary>A cron job's last run: the occurrence, how it stands, and when it ended.</summary>
/// <param name="Id">The occurrence, which opens as a run.</param>
/// <param name="ExecutedAt">When its last execution ended; left out while it is in progress.</param>
internal sealed record JobsCronLastRunView(
    Guid Id,
    JobStatus Status,
    DateTimeOffset? ExecutedAt,
    Guid? WorkflowInstanceId,
    JobWorkflowStatus? WorkflowStatus
)
{
    public static JobsCronLastRunView From(CronJobLastRun run) =>
        new(run.OccurrenceId, run.Status, run.ExecutedAt, run.WorkflowInstanceId, run.WorkflowStatus);
}

internal sealed record JobsCronJobList(IReadOnlyList<JobsCronJobView> Items);

/// <summary>What a stored or draft schedule would do, in the zone it fires in.</summary>
internal sealed record JobsSchedulePreview(
    string TimeZoneId,
    string? Reading,
    IReadOnlyList<DateTimeOffset> NextFires,
    string? ValidationMessage,
    IReadOnlyList<CronSkippedFire> Skipped
);

internal sealed record JobsSchedulePolicyList(IReadOnlyList<JobsSchedulePolicyView> Items);

/// <summary>A schedule policy with what references it.</summary>
internal sealed record JobsSchedulePolicyView(
    string Name,
    string? Description,
    string TimeZoneId,
    IReadOnlyList<DayOfWeek> AllowedDaysOfWeek,
    IReadOnlyList<ScheduleTimeWindow> TimeWindows,
    IReadOnlyList<DateOnly> ExcludedDates,
    IReadOnlyList<ScheduleAnnualDate> ExcludedAnnualDates,
    IReadOnlyList<string> DateProviderNames,
    IReadOnlyList<DateOnly> ProvidedExcludedDates,
    IReadOnlyList<string> RequiredPolicyNames,
    IReadOnlyList<string> ExcludedPolicyNames,
    long Version,
    bool DefinedInCode,
    IReadOnlyList<JobsSchedulePolicyCronJob> CronJobs,
    IReadOnlyList<string> ReferencingPolicyNames
)
{
    public static JobsSchedulePolicyView From(JobsDashboardSchedulePolicy info)
    {
        var policy = info.Policy;

        return new JobsSchedulePolicyView(
            policy.Name,
            policy.Description,
            policy.TimeZoneId,
            policy.AllowedDaysOfWeek,
            policy.TimeWindows,
            policy.ExcludedDates,
            policy.ExcludedAnnualDates,
            policy.DateProviderNames,
            policy.ProvidedExcludedDates,
            policy.RequiredPolicyNames,
            policy.ExcludedPolicyNames,
            policy.Version,
            policy.SeedOwner is not null,
            [.. info.CronJobs.Select(static x => new JobsSchedulePolicyCronJob(x.Id, x.Function))],
            info.ReferencingPolicyNames
        );
    }
}

internal sealed record JobsSchedulePolicyCronJob(Guid Id, string Function);

/// <summary>A registered function with what runs it and how its runs went in the last 24 hours.</summary>
internal sealed record JobsFunctionView(
    string Name,
    string ContractVersion,
    JobPriority Priority,
    int MaxConcurrency,
    string? RequestType,
    string? CronExpression,
    IReadOnlyList<string> ClaimedBy,
    int Succeeded,
    int Failed,
    int Running,
    int Waiting,
    DateTimeOffset? LastExecutedAt,
    IReadOnlyList<Guid> CronJobs,
    long? TimeoutMilliseconds = null,
    JsonElement? RequestSchema = null,
    JsonElement? RequestExample = null
);

internal sealed record JobsFunctionList(IReadOnlyList<JobsFunctionView> Items);

/// <summary>A live node and the functions its run filter claims, or <see langword="null"/> when it published none.</summary>
/// <param name="IsLocal">Whether this node serves the request.</param>
/// <param name="MaxConcurrency">The host max concurrency, or <see langword="null"/> when the node published none.</param>
/// <param name="Running">The runs the node holds in progress, at most the count cap.</param>
/// <param name="RunningCapped">Whether more runs are in progress than <paramref name="Running"/>.</param>
/// <param name="LastHeartbeatAt">The store-clock time of its latest heartbeat, or <see langword="null"/> without membership.</param>
/// <param name="LastHostException">
/// The serving node's last scheduler exception; always <see langword="null"/> on a peer, whose exception is known only
/// on that node.
/// </param>
/// <param name="LastHostExceptionAt">When <paramref name="LastHostException"/> was reported.</param>
/// <param name="SchedulerState">
/// Whether this node's scheduler loop is <c>Running</c>, <c>Stopped</c>, or <c>Unknown</c> when a peer cannot be
/// reached or forwarding is off.
/// </param>
/// <param name="SchedulerStateReason">
/// Why <paramref name="SchedulerState"/> is <c>Unknown</c>; <see langword="null"/> when the state is known.
/// </param>
internal sealed record JobsNodeView(
    string Identity,
    string State,
    string? Role,
    IReadOnlyList<string>? ClaimedFunctions,
    bool IsLocal,
    int? MaxConcurrency,
    int Running,
    bool RunningCapped,
    DateTimeOffset? LastHeartbeatAt,
    string? LastHostException,
    DateTimeOffset? LastHostExceptionAt,
    string SchedulerState,
    string? SchedulerStateReason
);

internal sealed record JobsNodeList(IReadOnlyList<JobsNodeView> Items);

/// <summary>
/// The scheduler state a peer reports over <c>/peer/scheduler</c>. <see cref="RunsScheduler"/> is false on a host
/// registered without background services, whose scheduler can be neither stopped nor started.
/// </summary>
internal sealed record JobsPeerSchedulerState(bool IsRunning, bool RunsScheduler);

/// <summary>
/// Runs per status for each local day of a range in one zone, by scheduled time, as of <paramref name="AsOf"/>.
/// </summary>
/// <param name="Exact">Whether every day was read, so shares of the totals are exact.</param>
internal sealed record JobsDailySeries(
    string Zone,
    DateOnly From,
    DateOnly To,
    DateTimeOffset AsOf,
    bool Exact,
    IReadOnlyList<JobsDailyBucket> Days
);

/// <summary>One local day: its UTC bounds, and its runs per status, or <see langword="null"/> when the store could not read it.</summary>
/// <param name="Counts">Every status with its count, zero included; <see langword="null"/> is written, never left out.</param>
internal sealed record JobsDailyBucket(
    DateOnly Date,
    DateTimeOffset Start,
    DateTimeOffset End,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] IReadOnlyDictionary<string, int>? Counts
);

/// <summary>An unmatched early signal reply awaiting a workflow enqueue; payloads stay hidden.</summary>
internal sealed record JobsUnmatchedSignalView(
    string Id,
    string SignalName,
    string Occurrence,
    string Version,
    string? TenantId,
    DateTimeOffset ReceivedAt,
    DateTimeOffset ExpiresAt
)
{
    public static JobsUnmatchedSignalView From(JobUnmatchedSignalReply reply) =>
        new(
            ComputeOpaqueId(reply.TenantId, reply.SignalName, reply.Occurrence),
            reply.SignalName,
            reply.Occurrence,
            reply.Version,
            reply.TenantId,
            reply.ReceivedAt,
            reply.ExpiresAt
        );

    /// <summary>
    /// Produces a deterministic, URL-safe, opaque row identifier for dashboard selection so raw tenant IDs, signal
    /// names, and business occurrences never appear in query parameters, browser history, or server logs.
    /// </summary>
    internal static string ComputeOpaqueId(string? tenantId, string signalName, string occurrence)
    {
        var scopeKey = JobContract.CanonicalScopeKey(tenantId);
        var canonical = string.Create(
            CultureInfo.InvariantCulture,
            $"{scopeKey.Length}:{scopeKey}|{signalName.Length}:{signalName}|{occurrence.Length}:{occurrence}"
        );
        return Convert.ToHexStringLower(
            System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(canonical))
        )[..32];
    }
}

internal sealed record JobsUnmatchedSignalList(
    IReadOnlyList<JobsUnmatchedSignalView> Items,
    string? NextCursor,
    DateTimeOffset SnapshotAt
);

/// <summary>One workflow instance row in the dashboard workflows list; payloads are never included.</summary>
internal sealed record JobsWorkflowListItemView(
    Guid Id,
    string Name,
    string RootFunction,
    JobWorkflowStatus Status,
    JobWorkflowEndReason? EndReason,
    DateTimeOffset? DeadlineAt,
    long Revision,
    string? TenantId,
    string? CorrelationId,
    DateTimeOffset CreatedAt,
    DateTimeOffset? CompletedAt,
    int CurrentCompensationRound,
    int FailedCompensationCount,
    int WaivedCompensationCount
)
{
    public static JobsWorkflowListItemView From(JobWorkflowListItem item) =>
        new(
            item.Id,
            item.Name,
            item.RootFunction,
            item.Status,
            item.EndReason,
            item.DeadlineAt,
            item.Revision,
            item.TenantId,
            item.CorrelationId,
            item.CreatedAt,
            item.CompletedAt,
            item.CurrentCompensationRound,
            item.FailedCompensationCount,
            item.WaivedCompensationCount
        );

    public static JobsWorkflowListItemView From(JobWorkflowRun run) =>
        new(
            run.Id,
            run.Name,
            run.RootFunction,
            run.Status,
            run.EndReason,
            run.DeadlineAt,
            run.Revision,
            run.TenantId,
            run.CorrelationId,
            run.CreatedAt,
            run.CompletedAt,
            CurrentCompensationRound: 0,
            FailedCompensationCount: run.TotalFailedCompensationCount,
            WaivedCompensationCount: run.WaivedCompensations.Count
        );
}

internal sealed record JobsWorkflowCursor(DateTimeOffset CreatedAt, Guid Id);

internal sealed record JobsWorkflowList(
    IReadOnlyList<JobsWorkflowListItemView> Items,
    int? Count,
    bool? CountCapped,
    string? NextCursor,
    DateTimeOffset SnapshotAt
);

internal sealed record JobsWaivedCompensationView(
    Guid CompensationJobId,
    Guid StepId,
    int Ordinal,
    string Function,
    string Actor,
    string Reason,
    DateTimeOffset WaivedAt
)
{
    public static JobsWaivedCompensationView From(JobWorkflowWaivedCompensation item) =>
        new(item.CompensationJobId, item.StepId, item.Ordinal, item.Function, item.Actor, item.Reason, item.WaivedAt);
}

/// <summary>Full workflow detail view for the dashboard workflow inspector; undo payloads stay hidden.</summary>
internal sealed record JobsWorkflowDetailView(
    Guid Id,
    string Name,
    string RootFunction,
    JobWorkflowStatus Status,
    JobWorkflowEndReason? EndReason,
    DateTimeOffset? DeadlineAt,
    long Revision,
    string? TenantId,
    string? CorrelationId,
    DateTimeOffset CreatedAt,
    DateTimeOffset? CompletedAt,
    DateTimeOffset? PurgeAfter,
    IReadOnlyDictionary<string, int> StepCounts,
    IReadOnlyDictionary<string, int> CompensationStepCounts,
    IReadOnlyList<Guid> FailedCompensationJobIds,
    int TotalFailedCompensationCount,
    bool HasMoreFailedCompensations,
    IReadOnlyList<JobsWaivedCompensationView> WaivedCompensations,
    IReadOnlyList<string> AvailableActions
)
{
    /// <summary>Gets the schedule policy the workflow was admitted under.</summary>
    public string? SchedulePolicyName { get; init; }

    /// <summary>Gets when the root was due.</summary>
    public DateTimeOffset? ScheduledAt { get; init; }

    /// <summary>Gets the instant the caller asked for, which the policy may have moved.</summary>
    public DateTimeOffset? RequestedScheduledAt { get; init; }

    public static JobsWorkflowDetailView From(JobWorkflowRun run)
    {
        var actions = new List<string>(5);
        if (run.AvailableActions.HasFlag(JobWorkflowActions.Cancel))
        {
            actions.Add("cancel");
        }

        if (run.AvailableActions.HasFlag(JobWorkflowActions.ResumeCompensation))
        {
            actions.Add("resume");
        }

        if (run.AvailableActions.HasFlag(JobWorkflowActions.SkipCompensation))
        {
            actions.Add("skip");
        }

        if (run.AvailableActions.HasFlag(JobWorkflowActions.Resolve))
        {
            actions.Add("resolve");
        }

        if (run.AvailableActions.HasFlag(JobWorkflowActions.Retry))
        {
            actions.Add("retry");
        }

        return new(
            run.Id,
            run.Name,
            run.RootFunction,
            run.Status,
            run.EndReason,
            run.DeadlineAt,
            run.Revision,
            run.TenantId,
            run.CorrelationId,
            run.CreatedAt,
            run.CompletedAt,
            run.PurgeAfter,
            run.StepCounts.ToDictionary(static kv => kv.Key.ToString(), static kv => kv.Value, StringComparer.Ordinal),
            run.CompensationStepCounts.ToDictionary(
                static kv => kv.Key.ToString(),
                static kv => kv.Value,
                StringComparer.Ordinal
            ),
            run.FailedCompensationJobIds,
            run.TotalFailedCompensationCount,
            run.HasMoreFailedCompensations,
            [.. run.WaivedCompensations.Select(JobsWaivedCompensationView.From)],
            actions
        );
    }
}

/// <summary>One compensation descriptor and linked undo job status in the workflow view; payloads stay hidden.</summary>
internal sealed record JobsWorkflowCompensationView(
    Guid DescriptorId,
    Guid StepId,
    string? StepName,
    Guid? UndoJobId,
    int Ordinal,
    int? Round,
    bool IsStatic,
    bool IsArmed,
    string Function,
    string ContractVersion,
    JobCompensationDescriptorState State,
    JobStatus? UndoStatus,
    int Retries,
    int RetryCount,
    string? FailureFingerprint,
    string? ExceptionMessage,
    string? WaivedBy,
    string? WaivedReason,
    DateTimeOffset? WaivedAt,
    DateTimeOffset CreatedAt,
    DateTimeOffset? ExecutedAt
)
{
    public static JobsWorkflowCompensationView From(JobWorkflowCompensationItem item)
    {
        var (_, message, _) = JobsViews.ReadException(item.ExceptionMessage);

        return new(
            item.DescriptorId,
            item.StepId,
            item.StepName,
            item.UndoJobId,
            item.Ordinal,
            item.Round,
            item.IsStatic,
            item.IsArmed,
            item.Function,
            item.ContractVersion,
            item.State,
            item.UndoStatus,
            item.Retries,
            item.RetryCount,
            item.FailureFingerprint,
            message,
            item.WaivedBy,
            item.WaivedReason,
            item.WaivedAt,
            item.CreatedAt,
            item.ExecutedAt
        );
    }
}

internal sealed record JobsWorkflowCompensationCursor(Guid StepId, int Ordinal);

internal sealed record JobsWorkflowCompensationList(
    IReadOnlyList<JobsWorkflowCompensationView> Items,
    string? NextCursor,
    DateTimeOffset SnapshotAt
);

internal sealed record JobsWorkflowEventView(
    long Revision,
    JobWorkflowEventKind Kind,
    JobWorkflowStatus Status,
    JobWorkflowEndReason? EndReason,
    int? CompensationRound,
    Guid? TargetJobId,
    string? Actor,
    string? Reason,
    string? Diagnostics,
    DateTimeOffset OccurredAt
)
{
    public static JobsWorkflowEventView From(JobWorkflowEvent e) =>
        new(
            e.Revision,
            e.Kind,
            e.Status,
            e.EndReason,
            e.CompensationRound,
            e.TargetJobId,
            e.Actor,
            e.Reason,
            e.Diagnostics,
            e.OccurredAt
        );
}

internal sealed record JobsWorkflowEventList(
    IReadOnlyList<JobsWorkflowEventView> Items,
    long? NextAfterRevision,
    bool HasMore,
    DateTimeOffset SnapshotAt
);

/// <summary>The id a create call returns.</summary>
internal sealed record JobsCreated(Guid Id);

[JsonSourceGenerationOptions(
    JsonSerializerDefaults.Web,
    UseStringEnumConverter = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
)]
[JsonSerializable(typeof(JobsRunView))]
[JsonSerializable(typeof(JobsRunDetail))]
[JsonSerializable(typeof(JobsRunList))]
[JsonSerializable(typeof(JobsAttemptList))]
[JsonSerializable(typeof(JobsCronJobView))]
[JsonSerializable(typeof(JobsCronJobList))]
[JsonSerializable(typeof(JobsSchedulePreview))]
[JsonSerializable(typeof(JobsSchedulePolicyView))]
[JsonSerializable(typeof(JobsSchedulePolicyList))]
[JsonSerializable(typeof(JobsFunctionView))]
[JsonSerializable(typeof(JobsFunctionList))]
[JsonSerializable(typeof(JobsNodeList))]
[JsonSerializable(typeof(JobsUnmatchedSignalView))]
[JsonSerializable(typeof(JobsUnmatchedSignalList))]
[JsonSerializable(typeof(JobUnmatchedSignalCursor))]
[JsonSerializable(typeof(JobsWorkflowListItemView))]
[JsonSerializable(typeof(JobsWorkflowCursor))]
[JsonSerializable(typeof(JobsWorkflowList))]
[JsonSerializable(typeof(JobsWaivedCompensationView))]
[JsonSerializable(typeof(JobsWorkflowDetailView))]
[JsonSerializable(typeof(JobsWorkflowCompensationView))]
[JsonSerializable(typeof(JobsWorkflowCompensationCursor))]
[JsonSerializable(typeof(JobsWorkflowCompensationList))]
[JsonSerializable(typeof(JobsWorkflowEventView))]
[JsonSerializable(typeof(JobsWorkflowEventList))]
[JsonSerializable(typeof(JobsPeerSchedulerState))]
[JsonSerializable(typeof(JobsDailySeries))]
[JsonSerializable(typeof(JobsCreated))]
[JsonSerializable(typeof(JobsTimeJobBody))]
[JsonSerializable(typeof(JobsCronJobBody))]
[JsonSerializable(typeof(JobsRunScope))]
[JsonSerializable(typeof(JobsRunSearchBody))]
[JsonSerializable(typeof(object))]
[JsonSerializable(typeof(JsonElement))]
internal sealed partial class JobsDashboardJsonContext : JsonSerializerContext;
