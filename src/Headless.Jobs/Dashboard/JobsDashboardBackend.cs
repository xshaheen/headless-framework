// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.Coordination;
using Headless.Hosting;
using Headless.Jobs.Internal;
using Headless.Jobs.Managers;
using Headless.Jobs.Temps;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Headless.Jobs;

/// <summary>The dashboard seam over the host's Jobs services.</summary>
internal sealed class JobsDashboardBackend(IServiceProvider services) : IJobsDashboardReader, IJobsDashboardWriter
{
    private readonly IServiceProvider _services = Argument.IsNotNull(services);

    // Resolved on first use: a dashboard module is built when the shell first reads its manifest, and none of these
    // services needs to exist before a request does.
    private IJobPersistenceProvider Store => field ??= _services.GetRequiredService<IJobPersistenceProvider>();

    private JobFunctionRegistry Registry => field ??= _services.GetRequiredService<JobFunctionRegistry>();

    private SchedulerOptionsBuilder SchedulerOptions =>
        field ??= _services.GetRequiredService<SchedulerOptionsBuilder>();

    private CronScheduleCache Cron => field ??= _services.GetRequiredService<CronScheduleCache>();

    private IJobScheduler Scheduling => field ??= _services.GetRequiredService<IJobScheduler>();

    private IJobsHostScheduler HostScheduler => field ??= _services.GetRequiredService<IJobsHostScheduler>();

    private JobsRequestSerializationOptions Serialization =>
        field ??= _services.GetRequiredService<JobsRequestSerializationOptions>();

    private ILogger Logger =>
        field ??= _services.GetService<ILogger<JobsDashboardBackend>>() ?? NullLogger<JobsDashboardBackend>.Instance;

    public TimeZoneInfo SchedulerTimeZone => SchedulerOptions.SchedulerTimeZone;

    public TimeSpan LateAfter => SchedulerOptions.FallbackIntervalChecker;

    public IReadOnlyList<JobsDashboardFunction> Functions =>
        field ??= [
            .. Registry
                .Descriptors.Values.OrderBy(static descriptor => descriptor.FunctionName, StringComparer.Ordinal)
                .Select(_DashboardFunction),
        ];

    private JobsDashboardFunction _DashboardFunction(JobFunctionDescriptor descriptor)
    {
        var (schema, example) = _RequestShape(descriptor);

        return new(
            descriptor.FunctionName,
            descriptor.ContractVersion,
            descriptor.Priority,
            descriptor.MaxConcurrency,
            Registry.RequestTypes.TryGetValue(descriptor.FunctionName, out var request) ? request.Item1 : null,
            string.IsNullOrWhiteSpace(descriptor.CronExpression) ? null : descriptor.CronExpression,
            Registry.GetExecutionTimeout(descriptor.FunctionName) is { } timeout
                ? Math.Max(1L, (long)Math.Ceiling(timeout.TotalMilliseconds))
                : null,
            schema,
            example
        );
    }

    private (JsonElement? Schema, JsonElement? Example) _RequestShape(JobFunctionDescriptor descriptor)
    {
        if (descriptor.RequestJsonSchema is null)
        {
            return (null, _Parse(descriptor.RequestExampleJson));
        }

        var schema = _Parse(descriptor.RequestJsonSchema)!.Value;

        return Serialization.ReadsSchemaNames(schema) ? (schema, _Parse(descriptor.RequestExampleJson)) : (null, null);
    }

    private static JsonElement? _Parse(string? json)
    {
        if (json is null)
        {
            return null;
        }

        using var document = JsonDocument.Parse(json);

        return document.RootElement.Clone();
    }

    public Guid? RowIdOf(object row)
    {
        return row switch
        {
            BaseJobEntity entity => entity.Id,
            CronJobOccurrenceEntity occurrence => occurrence.Id,
            _ => null,
        };
    }

    public Task<JobRunPage> ListRunsAsync(
        JobRunQuery query,
        JobRunCursor? after,
        int pageSize,
        CancellationToken cancellationToken
    )
    {
        return Store.ListJobRunsAsync(query, after, pageSize, cancellationToken);
    }

    public Task<JobRunCount> CountRunsAsync(JobRunQuery query, CancellationToken cancellationToken)
    {
        return Store.CountJobRunsAsync(query, cancellationToken: cancellationToken);
    }

    public Task<IReadOnlyList<JobCorrelatedRun>> ReadRunsByCorrelationAsync(
        string correlationId,
        int limit,
        CancellationToken cancellationToken
    )
    {
        return Store.ReadJobRunsByCorrelationAsync(correlationId, limit, cancellationToken);
    }

    public Task<JobRunSummary?> GetRunAsync(Guid id, CancellationToken cancellationToken)
    {
        return Store.GetJobRunAsync(id, cancellationToken);
    }

    public Task<IReadOnlyDictionary<Guid, JobRunSummary>> GetRunsAsync(
        JobRunKind kind,
        IReadOnlyCollection<Guid> ids,
        CancellationToken cancellationToken
    )
    {
        return Store.GetJobRunsAsync(kind, ids, cancellationToken);
    }

    public async Task<IReadOnlyList<Guid>> GetChildIdsAsync(Guid timeJobId, CancellationToken cancellationToken)
    {
        var children = await GetChildrenAsync(timeJobId, cancellationToken).ConfigureAwait(false);

        return [.. children.Select(static child => child.Id)];
    }

    public async Task<IReadOnlyList<JobsChildRun>> GetChildrenAsync(Guid timeJobId, CancellationToken cancellationToken)
    {
        var job = await Store.GetTimeJobByIdAsync(timeJobId, cancellationToken).ConfigureAwait(false);

        return job is null
            ? []
            :
            [
                .. job.Children.Select(static child => new JobsChildRun(
                    child.Id,
                    child.Function,
                    child.Status,
                    child.TraceParent
                )),
            ];
    }

    public async Task<IReadOnlyList<JobJoinBranch>> GetJoinBranchesAsync(
        Guid joinId,
        CancellationToken cancellationToken
    )
    {
        return await Store.GetJoinBranchesAsync(joinId, cancellationToken).ConfigureAwait(false);
    }

    public Task<JobWorkflowStatus?> GetWorkflowStatusAsync(Guid workflowId, CancellationToken cancellationToken) =>
        Store.GetWorkflowStatusAsync(workflowId, cancellationToken);

    public Task<JobWorkflowRun?> GetWorkflowAsync(Guid workflowId, CancellationToken cancellationToken) =>
        Store.GetWorkflowAsync(workflowId, cancellationToken);

    public Task<IReadOnlyList<JobWorkflowListItem>> ListWorkflowsAsync(
        JobWorkflowStatus? status,
        int limit,
        DateTimeOffset? afterCreatedAt,
        Guid? afterId,
        CancellationToken cancellationToken
    ) => Store.GetWorkflowsAsync(status, limit, afterCreatedAt, afterId, cancellationToken);

    public Task<JobRunCount> CountWorkflowsByStatusAsync(
        JobWorkflowStatus status,
        int cap,
        CancellationToken cancellationToken
    ) => Store.CountWorkflowsByStatusAsync(status, cap, cancellationToken);

    public Task<IReadOnlyList<JobWorkflowCompensationItem>> GetWorkflowCompensationsAsync(
        Guid workflowId,
        bool failedOnly,
        int limit,
        Guid? afterStepId,
        int? afterOrdinal,
        CancellationToken cancellationToken
    ) =>
        Store.GetWorkflowCompensationsAsync(
            workflowId,
            failedOnly,
            limit,
            afterStepId,
            afterOrdinal,
            cancellationToken
        );

    public Task<IReadOnlyList<JobWorkflowEvent>?> GetWorkflowEventsAsync(
        Guid workflowId,
        long? afterRevision,
        int limit,
        CancellationToken cancellationToken
    ) =>
        Store.GetWorkflowEventsAsync(
            workflowId,
            afterRevision,
            limit,
            callerTenantId: null,
            rejectCrossTenant: false,
            cancellationToken
        );

    public Task<IReadOnlyList<JobUnmatchedSignalReply>> GetUnmatchedSignalRepliesAsync(
        int limit,
        JobUnmatchedSignalCursor? after,
        CancellationToken cancellationToken
    ) => Store.GetUnmatchedSignalRepliesAsync(limit, after, cancellationToken);

    public async Task<IReadOnlyList<JobAttemptEntity>> GetAttemptsAsync(
        JobRunKind kind,
        Guid id,
        CancellationToken cancellationToken
    )
    {
        return kind == JobRunKind.TimeJob
            ? await Store.GetTimeJobAttemptsAsync(id, cancellationToken).ConfigureAwait(false)
            : await Store.GetCronJobOccurrenceAttemptsAsync(id, cancellationToken).ConfigureAwait(false);
    }

    public async Task<JobsDashboardRequest?> GetRequestAsync(
        JobRunKind kind,
        Guid id,
        CancellationToken cancellationToken
    )
    {
        byte[]? bytes;
        string function;
        string contractVersion;

        if (kind == JobRunKind.TimeJob)
        {
            var job = await Store.GetTimeJobByIdAsync(id, cancellationToken).ConfigureAwait(false);

            if (job is null || JobContract.IsWorkflowWaitFunction(job.Function))
            {
                return null;
            }

            (bytes, function, contractVersion) = (job.Request, job.Function, job.ContractVersion);
        }
        else
        {
            var occurrence = await Store.GetCronJobOccurrenceByIdAsync(id, cancellationToken).ConfigureAwait(false);

            if (occurrence is null)
            {
                return null;
            }

            (bytes, function, contractVersion) = (occurrence.Request, occurrence.Function, occurrence.ContractVersion);
        }

        if (bytes is not { Length: > 0 })
        {
            return null;
        }

        // A stored version this host no longer registers is shown, not parsed: binding it to today's type could
        // misreport its fields.
        if (
            Registry.Descriptors.TryGetValue(function, out var descriptor)
            && !string.Equals(contractVersion, descriptor.ContractVersion, StringComparison.Ordinal)
        )
        {
            return new JobsDashboardRequest(string.Empty, $"Unsupported contract version {contractVersion}");
        }

        return new JobsDashboardRequest(JobsHelper.ReadJobRequestAsString(bytes, Serialization), Unsupported: null);
    }

    public Task<IReadOnlyList<JobFailureGroup>> GetFailureGroupsAsync(
        DateTimeOffset recentSince,
        CancellationToken cancellationToken
    )
    {
        return Store.GetJobFailureGroupsAsync(recentSince, cancellationToken: cancellationToken);
    }

    public Task<JobOverviewFigures> GetOverviewFiguresAsync(DateTimeOffset now, CancellationToken cancellationToken)
    {
        return Store.GetJobOverviewFiguresAsync(now, LateAfter, cancellationToken);
    }

    public Task<IReadOnlyList<JobFunctionStats>> GetFunctionStatsAsync(
        DateTimeOffset since,
        CancellationToken cancellationToken
    )
    {
        return Store.GetJobFunctionStatsAsync(since, cancellationToken);
    }

    public async Task<CronJobEntity?> GetCronJobAsync(Guid id, CancellationToken cancellationToken)
    {
        return await Store.GetCronJobByIdAsync(id, cancellationToken).ConfigureAwait(false);
    }

    public Task<bool> HasUnfinishedRecurringWorkflowAsync(Guid cronJobId, CancellationToken cancellationToken)
    {
        return Store.HasUnfinishedRecurringWorkflowAsync(cronJobId, cancellationToken);
    }

    public async Task<IReadOnlyDictionary<Guid, CronJobEntity>> GetCronJobsByIdsAsync(
        IReadOnlyCollection<Guid> ids,
        CancellationToken cancellationToken
    )
    {
        Argument.IsNotNull(ids);

        if (ids.Count == 0)
        {
            return new Dictionary<Guid, CronJobEntity>();
        }

        Guid[] distinctIds = [.. ids.Distinct()];
        var result = new Dictionary<Guid, CronJobEntity>(distinctIds.Length);

        const int chunkSize = 500;
        for (var offset = 0; offset < distinctIds.Length; offset += chunkSize)
        {
            var chunk =
                offset == 0 && distinctIds.Length <= chunkSize
                    ? distinctIds
                    : distinctIds[offset..Math.Min(offset + chunkSize, distinctIds.Length)];

            var rows = await Store.GetCronJobsAsync(x => chunk.Contains(x.Id), cancellationToken).ConfigureAwait(false);

            foreach (var row in rows)
            {
                result[row.Id] = row;
            }
        }

        return result;
    }

    public async Task<IReadOnlyList<CronJobEntity>> GetCronJobsAsync(CancellationToken cancellationToken)
    {
        return await Store.GetCronJobsAsync(predicate: null, cancellationToken).ConfigureAwait(false);
    }

    public Task<IReadOnlyDictionary<Guid, CronJobLastRun>> GetCronJobLastRunsAsync(CancellationToken cancellationToken)
    {
        return Store.GetCronJobLastRunsAsync(cancellationToken);
    }

    public CronSchedulePreview Preview(string expression, string? timeZoneId, DateTimeOffset fromUtc, int count)
    {
        return Cron.Preview(expression, timeZoneId, fromUtc, count);
    }

    public async Task<IReadOnlyList<JobsDashboardSchedulePolicy>> GetSchedulePoliciesAsync(
        CancellationToken cancellationToken
    )
    {
        var snapshot = await Store.GetSchedulePoliciesAsync(cancellationToken).ConfigureAwait(false);
        var cronJobs = await Store.GetCronJobsAsync(predicate: null, cancellationToken).ConfigureAwait(false);

        return
        [
            .. snapshot
                .Policies.OrderBy(static policy => policy.Name, StringComparer.Ordinal)
                .Select(policy => new JobsDashboardSchedulePolicy(
                    policy,
                    [
                        .. cronJobs
                            .Where(x => string.Equals(x.SchedulePolicyName, policy.Name, StringComparison.Ordinal))
                            .OrderBy(static x => x.Function, StringComparer.Ordinal)
                            .ThenBy(static x => x.Id),
                    ],
                    SchedulePolicyPlanner.ReferencingPolicies(snapshot.Policies, policy.Name)
                )),
        ];
    }

    public async Task<bool> DeleteSchedulePolicyAsync(string name, CancellationToken cancellationToken)
    {
        return await _services
            .GetRequiredService<SchedulePolicyWriter>()
            .DeleteAsync(name, cancellationToken)
            .ConfigureAwait(false);
    }

    public ScheduleCalendars CreateScheduleCalendars()
    {
        return new ScheduleCalendars(_services.GetRequiredService<IJobPersistenceProvider>());
    }

    public async Task<CronSchedulePreview> PreviewAsync(
        string expression,
        string? timeZoneId,
        DateTimeOffset fromUtc,
        int count,
        ScheduleCalendars calendars,
        string? schedulePolicyName,
        CancellationToken cancellationToken
    )
    {
        ScheduleCalendar? calendar;

        try
        {
            calendar = await calendars.GetAsync(schedulePolicyName, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is JobSchedulePolicyNotFoundException or ArgumentException)
        {
            return CronSchedulePreview.Invalid(exception.Message);
        }

        return Cron.Preview(expression, timeZoneId, fromUtc, count, calendar);
    }

    public async Task<IReadOnlyList<JobsDashboardNode>> GetNodesAsync(CancellationToken cancellationToken)
    {
        var membership = _services.GetService<INodeMembership>();

        if (membership is null or NullNodeMembership)
        {
            // Without membership this host is the only node it knows of; a host whose job loops are off claims nothing.
            var runsJobs = HostScheduler is not NoOpJobsHostScheduler;

            return
            [
                new JobsDashboardNode(
                    SchedulerOptions.NodeId,
                    nameof(NodeLivenessState.Alive),
                    Role: null,
                    runsJobs ? Registry.RunFilter.ClaimedFunctions(Registry.Functions.Keys) : [],
                    // Without membership a claim stamps the configured node id.
                    Owner: SchedulerOptions.NodeId,
                    IsLocal: true,
                    SchedulerOptions.MaxConcurrency,
                    LastHeartbeatAt: null
                ),
            ];
        }

        var snapshot = await membership.GetLivenessSnapshotAsync(cancellationToken).ConfigureAwait(false);
        var local = membership.Identity;
        var cluster = membership.ClusterName;

        return
        [
            .. snapshot
                .Where(static node => node.State != NodeLivenessState.Dead)
                .Select(node => new JobsDashboardNode(
                    node.Identity.ToString(),
                    node.State.ToString(),
                    node.Role,
                    JobsNodeMetadata.TryReadClaimedFunctions(node.Metadata, out var claimed) ? claimed : null,
                    NodeOwnerTag.Format(cluster, node.Identity),
                    node.Identity == local,
                    // This host knows its own setting even when a peer runs a build that does not publish it.
                    node.Identity == local
                        ? SchedulerOptions.MaxConcurrency
                        : JobsNodeMetadata.ReadMaxConcurrency(node.Metadata),
                    node.LastHeartbeatAt
                )),
        ];
    }

    public Task<DateTimeOffset?> GetLatestChangeMarkerAsync(CancellationToken cancellationToken)
    {
        return Store.GetLatestChangeMarkerAsync(cancellationToken);
    }

    public Task<JobChangeCursor> GetChangeStartCursorAsync(CancellationToken cancellationToken)
    {
        return Store.GetChangeStartCursorAsync(cancellationToken);
    }

    public Task<JobChangePage> ReadChangesAsync(
        JobChangeCursor cursor,
        int pageSize,
        TimeSpan overlapWindow,
        CancellationToken cancellationToken
    )
    {
        return Store.ReadChangesAsync(cursor, pageSize, overlapWindow, cancellationToken);
    }

    public Task<JobRunCount> CountOperationScopeAsync(
        JobOperationScope scope,
        int cap,
        CancellationToken cancellationToken
    )
    {
        return Store.CountJobOperationScopeAsync(scope, cap, cancellationToken);
    }

    public Task<JobOperationChunk> ReadOperationScopeAsync(
        JobOperationScope scope,
        JobOperationCursor? after,
        int chunkSize,
        CancellationToken cancellationToken
    )
    {
        return Store.ReadJobOperationScopeAsync(scope, after, chunkSize, cancellationToken);
    }

    public async Task<JobRequeueOutcome> RequeueAsync(
        JobRunKind kind,
        Guid id,
        DateTimeOffset? expectedChangedAt,
        CancellationToken cancellationToken
    )
    {
        if (expectedChangedAt is not { } expected)
        {
            return kind == JobRunKind.TimeJob
                ? await Scheduling.RequeueAsync(id, cancellationToken).ConfigureAwait(false)
                : await Scheduling.RequeueOccurrenceAsync(id, cancellationToken).ConfigureAwait(false);
        }

        // The requeue is the rerun's cause, so the rerun links to it, as a single requeue's does.
        using var activity = JobsDiagnostics.StartSchedule(
            kind == JobRunKind.TimeJob ? JobType.TimeJob : JobType.CronJobOccurrence,
            function: null
        );
        activity?.SetTag("headless.job.id", id.ToString());
        var traceParent = JobTraceParent.Capture(activity);

        var outcome =
            kind == JobRunKind.TimeJob
                ? await Store
                    .RequeueTimeJobIfUnchangedAsync(id, expected, traceParent, cancellationToken)
                    .ConfigureAwait(false)
                : await Store
                    .RequeueCronJobOccurrenceIfUnchangedAsync(id, expected, traceParent, cancellationToken)
                    .ConfigureAwait(false);

        if (outcome == JobRequeueOutcome.Requeued)
        {
            HostScheduler.Restart();
        }

        return outcome;
    }

    public Task<bool> CancelAsync(Guid id, CancellationToken cancellationToken)
    {
        return Scheduling.CancelAsync(id, cancellationToken);
    }

    public async Task<bool> ResumeWorkflowCompensationAsync(
        Guid workflowId,
        JobWorkflowRepair repair,
        CancellationToken cancellationToken
    )
    {
        var result = await Store
            .ResumeWorkflowCompensationAsync(
                workflowId,
                repair,
                callerTenantId: null,
                rejectCrossTenant: false,
                cancellationToken
            )
            .ConfigureAwait(false);

        if (result.Accepted && result.WakeScheduler)
        {
            HostScheduler.Restart();
        }

        return result.Accepted;
    }

    public async Task<bool> SkipWorkflowCompensationAsync(
        Guid workflowId,
        Guid compensationJobId,
        JobWorkflowRepair repair,
        CancellationToken cancellationToken
    )
    {
        var result = await Store
            .SkipWorkflowCompensationAsync(
                workflowId,
                compensationJobId,
                repair,
                callerTenantId: null,
                rejectCrossTenant: false,
                cancellationToken
            )
            .ConfigureAwait(false);

        if (result.Accepted && result.WakeScheduler)
        {
            HostScheduler.Restart();
        }

        return result.Accepted;
    }

    public async Task<bool> ResolveWorkflowAsync(
        Guid workflowId,
        JobWorkflowRepair repair,
        CancellationToken cancellationToken
    )
    {
        var result = await Store
            .ResolveWorkflowAsync(workflowId, repair, callerTenantId: null, rejectCrossTenant: false, cancellationToken)
            .ConfigureAwait(false);

        if (
            result.Accepted
            && result.FinalStatus is { } finalStatus
            && result.RootFunction is { } rootFunction
            && _services.GetService<JobsMetrics>() is { } metrics
            && _services.GetService<JobsFunctionTagBound>() is { } tagBound
        )
        {
            metrics.WorkflowCompleted(tagBound, rootFunction, finalStatus);
        }

        return result.Accepted;
    }

    public async Task<bool> RetryWorkflowAsync(
        Guid workflowId,
        JobWorkflowRepair repair,
        CancellationToken cancellationToken
    )
    {
        var result = await Store
            .RetryWorkflowAsync(workflowId, repair, callerTenantId: null, rejectCrossTenant: false, cancellationToken)
            .ConfigureAwait(false);

        if (result.Accepted)
        {
            if (
                result.RootFunction is { } rootFunction
                && _services.GetService<JobsMetrics>() is { } metrics
                && _services.GetService<JobsFunctionTagBound>() is { } tagBound
            )
            {
                metrics.WorkflowRetried(tagBound, rootFunction);
            }

            if (result.WakeScheduler)
            {
                HostScheduler.Restart();
            }
        }

        return result.Accepted;
    }

    public async Task<bool> DeleteAsync(
        JobRunKind kind,
        Guid id,
        DateTimeOffset expectedChangedAt,
        CancellationToken cancellationToken
    )
    {
        var deleted =
            kind == JobRunKind.TimeJob
                ? await Store
                    .RemoveTimeJobIfUnchangedAsync(id, expectedChangedAt, cancellationToken)
                    .ConfigureAwait(false)
                : await Store
                    .RemoveCronJobOccurrenceIfUnchangedAsync(id, expectedChangedAt, cancellationToken)
                    .ConfigureAwait(false);

        // The scheduler may hold the deleted run as its next one to fire; a restart makes it pick the next again.
        if (
            deleted
            && _services.GetService<JobsExecutionContext>() is { } execution
            && execution.Functions.Any(function => function.JobId == id)
        )
        {
            HostScheduler.Restart();
        }

        return deleted;
    }

    public async Task<string?> EditTimeJobAsync(
        Guid id,
        JobsDashboardTimeJobEdit edit,
        CancellationToken cancellationToken
    )
    {
        Argument.IsNotNull(edit);

        var job = await Store.GetTimeJobByIdAsync(id, cancellationToken).ConfigureAwait(false);

        if (job is null)
        {
            return "This run no longer exists";
        }

        if (edit.ScheduledAt is { } at)
        {
            job.ScheduledAt = at;
        }

        if (edit.ReplacesRequest)
        {
            try
            {
                job.Request = _Request(job.Function, edit.RequestJson);
            }
            catch (ArgumentException exception)
            {
                return exception.Message;
            }
        }

        if (edit.Retries is { } retries)
        {
            job.Retries = retries;
        }

        if (edit.RetryDelays is { } retryDelays)
        {
            job.RetryDelays = retryDelays;
        }

        var result = await _services
            .GetRequiredService<ITimeJobManager>()
            .UpdateAsync(job, cancellationToken)
            .ConfigureAwait(false);

        if (result.IsSucceeded)
        {
            return null;
        }

        // The edit guard's refusal is written for a developer; a run that a node claimed since it was read is the
        // case an operator meets.
        return result.Exception is InvalidOperationException
            ? "Started since it was read — it can no longer be edited"
            : _MaskedMessage(result.Exception);
    }

    public async Task<Guid?> DuplicateTimeJobAsync(
        Guid id,
        DateTimeOffset? scheduledAt,
        CancellationToken cancellationToken
    )
    {
        var source = await Store.GetTimeJobByIdAsync(id, cancellationToken).ConfigureAwait(false);

        if (source is null)
        {
            return null;
        }

        // The stored bytes are copied as they are: the copy runs the same request, never one re-serialized through
        // today's type. The keyed identity, chain links, and run state stay with the source.
        var copy = new TimeJobEntity
        {
            Function = _RegisteredFunction(source.Function),
            ContractVersion = source.ContractVersion,
            ScheduledAt = scheduledAt,
            Request = source.Request?.ToArray(),
            Description = source.Description,
            Retries = source.Retries,
            RetryDelays = source.RetryDelays?.ToArray(),
            TenantId = source.TenantId,
            Culture = source.Culture,
            UICulture = source.UICulture,
            OnNodeDeath = source.OnNodeDeath,
            MaxLatenessTicks = source.MaxLatenessTicks,
            SchedulePolicyName = source.SchedulePolicyName,
        };

        // Preserve the source row's exact stored culture pair (including null or single-slot values) so duplicating
        // from the dashboard never re-stamps the operator's ambient culture while still running tenancy and validation.
        using var preserveCulture = JobCultureValidation.PreserveStoredCultureScope();
        var created = await _services
            .GetRequiredService<ITimeJobManager>()
            .AddAsync(copy, cancellationToken)
            .ConfigureAwait(false);

        return created.Id;
    }

    public async Task<bool> ForceDeleteTimeJobAsync(Guid id, CancellationToken cancellationToken)
    {
        var deleted = await Store.RemoveCancelRequestedTimeJobAsync(id, cancellationToken).ConfigureAwait(false);

        // This node may be the one running it, or hold it as its next to fire; a restart drops the stale entry.
        if (
            deleted
            && _services.GetService<JobsExecutionContext>() is { } execution
            && execution.Functions.Any(function => function.JobId == id)
        )
        {
            HostScheduler.Restart();
        }

        return deleted;
    }

    public async Task<int?> DeleteCronJobAsync(Guid id, CancellationToken cancellationToken)
    {
        var removed = await Store.RemoveIdleCronJobAsync(id, cancellationToken).ConfigureAwait(false);

        // The scheduler may hold one of its occurrences as its next to fire, as the cron job manager's delete does.
        if (
            removed is not null
            && _services.GetService<JobsExecutionContext>() is { } execution
            && execution.Functions.Any(function => function.ParentId == id)
        )
        {
            HostScheduler.Restart();
        }

        return removed;
    }

    public Task<bool> PauseCronJobAsync(Guid id, CancellationToken cancellationToken)
    {
        return Scheduling.PauseCronAsync(id, cancellationToken);
    }

    public Task<bool> ResumeCronJobAsync(Guid id, CancellationToken cancellationToken)
    {
        return Scheduling.ResumeCronAsync(id, cancellationToken);
    }

    public async Task<JobsDashboardWorkflowStart> RunRecurringWorkflowNowAsync(
        Guid id,
        CancellationToken cancellationToken
    )
    {
        var definition = await Store.GetCronJobByIdAsync(id, cancellationToken).ConfigureAwait(false);

        if (definition?.WorkflowTemplate is not { } bytes)
        {
            return new(RecurringWorkflowRunNowOutcome.DefinitionChanged);
        }

        using var activity = JobsDiagnostics.StartSchedule(JobType.TimeJob, definition.Function);
        var time = _services.GetRequiredService<TimeProvider>();
        var guidGenerator = _services.GetRequiredService<IGuidGenerator>();
        var now = time.GetUtcNow();
        var workflow = JobsManager.AssembleRecurringWorkflow(
            definition,
            RecurringWorkflowTemplate.Deserialize(bytes),
            rootDueAt: null,
            now,
            JobTraceParent.Capture(activity),
            guidGenerator,
            SchedulerOptions.WorkflowRetentionSeconds
        );
        var occurrence = new CronJobOccurrenceEntity
        {
            Id = guidGenerator.Create(),
            CronJobId = id,
            TraceParent = workflow.Root.TraceParent,
            CreatedAt = now,
            UpdatedAt = now,
        };
        var result = await Store
            .MaterializeRunNowRecurringWorkflowAsync(
                occurrence,
                workflow,
                definition.ScheduleRevision,
                cancellationToken
            )
            .ConfigureAwait(false);

        if (result.Outcome != RecurringWorkflowRunNowOutcome.Started)
        {
            return new(result.Outcome);
        }

        // The steps are ordinary time jobs due now; the scheduler picks them up.
        HostScheduler.Restart();

        return new(result.Outcome, occurrence.Id, workflow.Instance.Id);
    }

    public async Task<Guid> RunCronJobNowAsync(Guid id, CancellationToken cancellationToken)
    {
        // Unlike an occurrence the scheduler generates, a run-now has a cause: the dashboard request. Its run links to it.
        using var activity = JobsDiagnostics.StartSchedule(JobType.CronJobOccurrence, function: null);
        var now = _services.GetRequiredService<TimeProvider>().GetUtcNow();
        var occurrence = new CronJobOccurrenceEntity
        {
            Id = _services.GetRequiredService<IGuidGenerator>().Create(),
            Status = JobStatus.Idle,
            CronJobId = id,
            TraceParent = JobTraceParent.Capture(activity),
            CreatedAt = now,
            UpdatedAt = now,
        };
        activity?.SetTag("headless.job.id", occurrence.Id.ToString());

        // The store stamps the due time on its own clock: if the immediate acquire below loses (a saturated cluster
        // limit, say), the fallback sweep must find the occurrence due on the database clock, not a skew later.
        await Store.InsertRunNowCronJobOccurrenceAsync(occurrence, cancellationToken).ConfigureAwait(false);

        var dispatcher = _services.GetRequiredService<IJobsDispatcher>();
        if (!dispatcher.IsEnabled)
        {
            return occurrence.Id;
        }

        var admitted = false;

        try
        {
            // The occurrence is already committed; the claim uses CancellationToken.None so a cancelled request cannot
            // strand a committed lease. Dispatch keeps the caller's token and hands claims back on cancellation.
            var acquired = Store is IJobImmediateAdmission admission
                ? await admission
                    .QueueImmediateCronOccurrencesAsync([occurrence.Id], CancellationToken.None)
                    .ConfigureAwait(false)
                : [];

            if (acquired.Length > 0)
            {
                var claimed = acquired[0];
                var context = new JobExecutionState
                {
                    ParentId = claimed.CronJobId,
                    FunctionName = claimed.Function,
                    ContractVersion = claimed.ContractVersion,
                    CorrelationId = claimed.CorrelationId,
                    CausationId = claimed.CausationId,
                    TraceParent = claimed.TraceParent,
                    TenantId = claimed.TenantId,
                    Culture = claimed.Culture,
                    UICulture = claimed.UICulture,
                    JobId = claimed.Id,
                    Type = JobType.CronJobOccurrence,
                    Retries = claimed.CronJob.Retries,
                    RetryDelays = claimed.CronJob.RetryDelays,
                    ScheduledAt = claimed.ScheduledAt,
                    ClaimOwner = claimed.Lease.Holder,
                    ClaimGeneration = claimed.Lease.Generation,
                };

                // Canonical hydration: also stamps CachedMaxConcurrency, so an on-demand run acquires the same
                // per-function concurrency gate as scheduler pickups instead of silently bypassing the limit.
                JobsExecutionContext.CacheFunctionReferences(context, Registry);

                await dispatcher
                    .DispatchAsync([context], _ => admitted = true, cancellationToken)
                    .ConfigureAwait(false);
            }
        }
#pragma warning disable CA1031 // The occurrence is already committed; immediate admission is best-effort and the scheduler recovers.
        catch (Exception exception)
#pragma warning restore CA1031
        {
            Logger.LogRunNowImmediateStartFailed(exception, occurrence.Id, id);
        }

        // Nothing started here: the claim took no row, the dispatcher handed it back, or the start failed.
        if (!admitted)
        {
            HostScheduler.Restart();
        }

        return occurrence.Id;
    }

    public async Task<string?> UpdateCronScheduleAsync(
        Guid id,
        string expression,
        string? timeZoneId,
        string? schedulePolicyName,
        CancellationToken cancellationToken
    )
    {
        var cronJob = await Store.GetCronJobByIdAsync(id, cancellationToken).ConfigureAwait(false);

        if (cronJob is null)
        {
            return "This cron job no longer exists";
        }

        cronJob.Expression = expression;
        cronJob.TimeZoneId = string.IsNullOrWhiteSpace(timeZoneId) ? null : timeZoneId;
        cronJob.SchedulePolicyName = string.IsNullOrWhiteSpace(schedulePolicyName) ? null : schedulePolicyName;

        var result = await _services
            .GetRequiredService<ICronJobManager>()
            .UpdateAsync(cronJob, cancellationToken)
            .ConfigureAwait(false);

        return result.IsSucceeded ? null : _MaskedMessage(result.Exception);
    }

    public async Task<Guid> AddTimeJobAsync(JobsDashboardTimeJobDraft draft, CancellationToken cancellationToken)
    {
        Argument.IsNotNull(draft);

        var root = _BuildTimeJob(draft, path: string.Empty);
        var created = await _services
            .GetRequiredService<ITimeJobManager>()
            .AddAsync(root, cancellationToken)
            .ConfigureAwait(false);

        return created.Id;
    }

    public async Task<Guid> AddCronJobAsync(JobsDashboardCronJobDraft draft, CancellationToken cancellationToken)
    {
        Argument.IsNotNull(draft);

        var cronJob = new CronJobEntity
        {
            Function = _RegisteredFunction(draft.Function),
            Expression = draft.Expression,
            TimeZoneId = string.IsNullOrWhiteSpace(draft.TimeZoneId) ? null : draft.TimeZoneId,
            SchedulePolicyName = draft.SchedulePolicyName,
            Request = _Request(draft.Function, draft.RequestJson),
            Description = draft.Description,
            Retries = draft.Retries,
            RetryDelays = draft.RetryDelays,
        };

        var created = await _services
            .GetRequiredService<ICronJobManager>()
            .AddAsync(cronJob, cancellationToken)
            .ConfigureAwait(false);

        return created.Id;
    }

    public Task<IReadOnlyList<JobRunBucket>> CountRunsByBucketAsync(
        JobRunQuery query,
        IReadOnlyList<DateTimeOffset> boundaries,
        CancellationToken cancellationToken
    )
    {
        return Store.CountJobRunsByBucketAsync(query, boundaries, cancellationToken);
    }

    public Task<IReadOnlyDictionary<string, JobRunCount>> CountRunningByOwnerAsync(CancellationToken cancellationToken)
    {
        return Store.CountInProgressJobRunsByOwnerAsync(cancellationToken: cancellationToken);
    }

    // A manager's failure can come from the store, and its message reaches the operator's browser, so it is masked
    // like a log entry's.
    private string _MaskedMessage(Exception exception)
    {
        var message = exception.Message;

        return _services.GetService<ILogTextMasker>()?.Mask(message) ?? message;
    }

    private TimeJobEntity _BuildTimeJob(JobsDashboardTimeJobDraft draft, string path)
    {
        string function;
        byte[]? request;

        try
        {
            function = _RegisteredFunction(draft.Function);
            request = _Request(draft.Function, draft.RequestJson);
        }
        catch (ArgumentException exception) when (path.Length > 0)
        {
            throw new JobsDraftStepException(path, exception);
        }

        var job = new TimeJobEntity
        {
            Function = function,
            ScheduledAt = draft.ScheduledAt,
            Request = request,
            Description = draft.Description,
            Retries = draft.Retries,
            RetryDelays = draft.RetryDelays,
            RunCondition = path.Length == 0 ? null : draft.RunCondition,
            // The policy judges the root's due time; a chain step runs when its parent finishes.
            SchedulePolicyName = path.Length == 0 ? draft.SchedulePolicyName : null,
            SchedulePolicyViolationAction = draft.ViolationAction,
        };

        var index = 0;

        foreach (var child in draft.Children)
        {
            var childPath = string.Create(CultureInfo.InvariantCulture, $"{path}children[{index++}].");
            job.Children.Add(_BuildTimeJob(child, childPath));
        }

        return job;
    }

    private string _RegisteredFunction(string function)
    {
        return Registry.Descriptors.ContainsKey(function)
            ? function
            : throw new ArgumentException($"No function named '{function}' is registered.", nameof(function));
    }

    // The request is bound to the function's request type before it is stored, so a payload the handler could not
    // read is refused here rather than failing every run.
    private byte[]? _Request(string function, string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        if (!Registry.RequestTypes.TryGetValue(function, out var requestType))
        {
            throw new ArgumentException($"Function '{function}' takes no request.", nameof(json));
        }

        object? value;

        try
        {
            value = JsonSerializer.Deserialize(json, Serialization.SerializerOptions.GetTypeInfo(requestType.Item2));
        }
        catch (JsonException exception)
        {
            throw new ArgumentException(
                $"The request is not a valid {requestType.Item1}: {exception.Message}",
                nameof(json),
                exception
            );
        }

        return value is null ? null : JobsHelper.CreateJobRequest(value, requestType.Item2, Serialization);
    }
}

/// <summary>
/// The refusal of one step of a chain draft, so the caller can name the field of the step that caused it.
/// </summary>
/// <param name="stepPath">The path of the step inside the draft, such as <c>children[1].</c>.</param>
/// <param name="cause">The refusal, whose parameter name and message this exception keeps.</param>
#pragma warning disable CA1032 // Only the backend raises it, and it always has a step and a cause.
internal sealed class JobsDraftStepException(string stepPath, ArgumentException cause)
    : ArgumentException(cause.Message, cause)
#pragma warning restore CA1032
{
    public string StepPath { get; } = stepPath;

    public override string? ParamName => cause.ParamName;
}

internal static partial class JobsDashboardBackendLog
{
    [LoggerMessage(
        EventId = 3413,
        EventName = "RunNowImmediateStartFailed",
        Level = LogLevel.Warning,
        Message = "Immediate start for committed run-now occurrence {OccurrenceId} of cron job {CronJobId} failed; the scheduler was woken to claim it."
    )]
    internal static partial void LogRunNowImmediateStartFailed(
        this ILogger logger,
        Exception exception,
        Guid occurrenceId,
        Guid cronJobId
    );
}
