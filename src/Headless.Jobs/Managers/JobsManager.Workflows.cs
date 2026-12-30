// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.Jobs.BackgroundServices;
using Headless.Jobs.Internal;
using Headless.UnitOfWork;
using Microsoft.Extensions.Logging;

namespace Headless.Jobs.Managers;

internal partial class JobsManager
{
    internal Task<TimeJobEntity> AddWorkflowAsync(
        TimeJobEntity root,
        string? workflowName,
        IReadOnlyList<PendingStaticCompensation> staticCompensations,
        TimeSpan? deadlineDuration,
        DateTimeOffset? deadlineAt,
        IUnitOfWork? unitOfWork,
        CancellationToken cancellationToken
    )
    {
        Argument.IsNotNull(root);
        Argument.IsNotNull(staticCompensations);
        if (deadlineDuration is not null && deadlineAt is not null)
        {
            throw new InvalidOperationException(
                "A workflow cannot specify both a relative deadline duration and an absolute deadline instant."
            );
        }

        if (deadlineDuration is { } duration)
        {
            JobContract.ValidateWorkflowDeadline(duration, nameof(deadlineDuration));
        }

        JobIntentFingerprint.RejectOrdinaryMutation(root);
        _RejectReservedWorkflowFieldsOnTree(root, allowStepMetadata: true);

        return _AddWorkflowCoreAsync(
            root,
            workflowName,
            staticCompensations,
            deadlineDuration,
            deadlineAt,
            unitOfWork,
            cancellationToken
        );
    }

    internal async Task<JobWorkflowRun?> GetWorkflowAsync(Guid workflowId, CancellationToken cancellationToken)
    {
        var run = await persistenceProvider.GetWorkflowAsync(workflowId, cancellationToken).ConfigureAwait(false);
        if (run is null)
        {
            return null;
        }

        return JobContract.IsWorkflowTenantAllowed(run.TenantId, _currentTenant?.Id, _rejectCrossTenant) ? run : null;
    }

    internal Task<IReadOnlyList<JobWorkflowEvent>?> GetWorkflowEventsAsync(
        Guid workflowId,
        long? afterRevision,
        int limit,
        CancellationToken cancellationToken
    )
    {
        return persistenceProvider.GetWorkflowEventsAsync(
            workflowId,
            afterRevision,
            limit,
            _currentTenant?.Id,
            _rejectCrossTenant,
            cancellationToken
        );
    }

    internal async Task<bool> ResumeCompensationAsync(
        Guid workflowId,
        JobWorkflowRepair repair,
        CancellationToken cancellationToken
    )
    {
        var result = await persistenceProvider
            .ResumeWorkflowCompensationAsync(
                workflowId,
                repair,
                _currentTenant?.Id,
                _rejectCrossTenant,
                cancellationToken
            )
            .ConfigureAwait(false);

        if (!result.Accepted)
        {
            return false;
        }

        await _TryNotifyWorkflowChangedAsync(workflowId).ConfigureAwait(false);

        if (result.WakeScheduler)
        {
            _jobsHostScheduler.Restart();
        }

        return true;
    }

    internal async Task<bool> SkipCompensationAsync(
        Guid workflowId,
        Guid compensationJobId,
        JobWorkflowRepair repair,
        CancellationToken cancellationToken
    )
    {
        var result = await persistenceProvider
            .SkipWorkflowCompensationAsync(
                workflowId,
                compensationJobId,
                repair,
                _currentTenant?.Id,
                _rejectCrossTenant,
                cancellationToken
            )
            .ConfigureAwait(false);

        if (!result.Accepted)
        {
            return false;
        }

        await _TryNotifyWorkflowChangedAsync(workflowId).ConfigureAwait(false);

        if (result.WakeScheduler)
        {
            _jobsHostScheduler.Restart();
        }

        return true;
    }

    internal async Task<bool> ResolveWorkflowAsync(
        Guid workflowId,
        JobWorkflowRepair repair,
        CancellationToken cancellationToken
    )
    {
        var result = await persistenceProvider
            .ResolveWorkflowAsync(workflowId, repair, _currentTenant?.Id, _rejectCrossTenant, cancellationToken)
            .ConfigureAwait(false);

        if (!result.Accepted)
        {
            return false;
        }

        await _TryNotifyWorkflowChangedAsync(workflowId).ConfigureAwait(false);

        if (result.FinalStatus is { } finalStatus && result.RootFunction is { } rootFunction)
        {
            _metrics.WorkflowCompleted(_functionTags, rootFunction, finalStatus);
        }

        return true;
    }

    internal async Task<bool> RetryWorkflowAsync(
        Guid workflowId,
        JobWorkflowRepair repair,
        CancellationToken cancellationToken
    )
    {
        var result = await persistenceProvider
            .RetryWorkflowAsync(workflowId, repair, _currentTenant?.Id, _rejectCrossTenant, cancellationToken)
            .ConfigureAwait(false);

        if (!result.Accepted)
        {
            return false;
        }

        await _TryNotifyWorkflowChangedAsync(workflowId).ConfigureAwait(false);

        if (result.RootFunction is { } rootFunction)
        {
            _metrics.WorkflowRetried(_functionTags, rootFunction);
        }

        if (result.WakeScheduler)
        {
            _jobsHostScheduler.Restart();
        }

        return true;
    }

    internal async Task<bool> CancelWorkflowAsync(Guid workflowId, CancellationToken cancellationToken)
    {
        var result = await persistenceProvider
            .CancelWorkflowAsync(workflowId, _currentTenant?.Id, _rejectCrossTenant, cancellationToken)
            .ConfigureAwait(false);

        if (!result.Accepted)
        {
            return false;
        }

        await _TryNotifyWorkflowChangedAsync(workflowId).ConfigureAwait(false);

        if (
            result.InstanceTransitioned
            && result.FinalStatus is { } finalStatus
            && result.RootFunction is { } rootFunction
        )
        {
            _metrics.WorkflowCompleted(_functionTags, rootFunction, finalStatus);
        }

        foreach (var cancelledId in result.CancelledIds)
        {
            try
            {
                await notificationHubSender.CanceledJobNotifyAsync(cancelledId).ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                _logger.LogRemovalNotificationFailed(exception, "Workflow cancellation", cancelledId);
            }
        }

        if (result.WakeScheduler)
        {
            _jobsHostScheduler.Restart();
        }
        else if (!result.InstanceTransitioned)
        {
            // Committed already: re-stamp a ready completion row promptly (even if scheduled in the future), leaving a
            // missed release to the overdue fallback because the cancel transaction already brought future due times forward.
            try
            {
                var earliest = await persistenceProvider
                    .ReleaseWorkflowCompletionAsync(workflowId, CancellationToken.None)
                    .ConfigureAwait(false);
                if (earliest is not null)
                {
                    _jobsHostScheduler.RestartIfNeeded(earliest);
                }
            }
            catch (Exception exception)
            {
                _logger.LogRemovalNotificationFailed(exception, "Workflow completion release", workflowId);
            }
        }

        return true;
    }

    internal async Task<JobSignalOutcome> SendWorkflowSignalAsync(
        string signalName,
        string version,
        string occurrence,
        string payloadDigest,
        byte[] payload,
        JobSignalOptions? options,
        IUnitOfWork? unitOfWork,
        CancellationToken cancellationToken
    )
    {
        var validatedSignalName = JobContract.ValidateName(signalName);
        var validatedVersion = JobContract.ValidateVersion(version);
        var validatedOccurrence = JobContract.ValidateName(occurrence);
        Argument.IsNotNullOrWhiteSpace(payloadDigest);
        Argument.IsNotNull(payload);

        var resolvedTenantId = _ResolveSignalTargetTenant(options);

        var coordinated = _TryCaptureCoordinatedContext(
            unitOfWork,
            JobContract.WorkflowWaitFunction,
            CoordinatedContextValidation.Signal
        );

        var request = new JobSignalSendRequest
        {
            TenantId = resolvedTenantId,
            SignalName = validatedSignalName,
            Version = validatedVersion,
            Occurrence = validatedOccurrence,
            PayloadDigest = payloadDigest,
            Payload = payload,
            EarlyReplyLifetime = _signalEarlyReplyLifetime,
            MaxUnmatchedReplies = _maxUnmatchedSignalReplies,
        };

        if (coordinated is { } context)
        {
            _PrepareCoordinatedWrite(context);
            var result = await context
                .Writer.WriteWorkflowSignalAsync(request, context.Relational, cancellationToken)
                .ConfigureAwait(false);

            var postCommit = new SignalCommittedSignal(this, result);
            if (result.ChangedJobIds.Count > 0)
            {
                _SignalOnCommit(context, postCommit, JobChangeKind.TimeJob, [.. result.ChangedJobIds]);
            }
            else if (
                result.EarliestWakeAt is not null
                || result.ReplacedExpiredReply is not null
                || result.DiscardedVersionMismatches.Count > 0
            )
            {
                _SignalOnCommit(context.UnitOfWork, postCommit);
            }

            return result.Outcome;
        }

        var directResult = await persistenceProvider
            .SendWorkflowSignalAsync(request, cancellationToken)
            .ConfigureAwait(false);

        _ApplySignalSideEffects(directResult);
        return directResult.Outcome;
    }

    private string? _ResolveSignalTargetTenant(JobSignalOptions? options)
    {
        // Validate any present ambient tenant before handling explicit targeting or system fallback so a malformed
        // ambient ID never routes to system scope or bypasses strict cross-tenant enforcement.
        var ambient = _currentTenant?.Id;
        if (ambient is not null)
        {
            JobTenantValidation.ValidateTenantId(ambient);
        }

        if (options?.TenantId is { } explicitTenant)
        {
            JobTenantValidation.ValidateTenantId(explicitTenant);
            JobTenantValidation.CheckCrossTenant(explicitTenant, ambient, _rejectCrossTenant);
            return explicitTenant;
        }

        return ambient;
    }

    private void _ReportExpiredUnmatchedReplies(IReadOnlyList<ExpiredUnmatchedSignalReply>? expiredReplies)
    {
        if (expiredReplies is not { Count: > 0 })
        {
            return;
        }

        _metrics.UnmatchedSignalRepliesExpired(expiredReplies.Count);
        foreach (var expired in expiredReplies)
        {
            JobsSignalLog.UnmatchedEarlyReplyExpired(
                _logger,
                expired.SignalName,
                expired.Version ?? string.Empty,
                expired.TenantId is null ? "system" : "tenant"
            );
        }
    }

    private void _ApplySignalSideEffects(JobSignalSendResult result)
    {
        if (result.ReplacedExpiredReply is { } expired)
        {
            _ReportExpiredUnmatchedReplies([expired]);
        }

        foreach (var discarded in result.DiscardedVersionMismatches)
        {
            JobsSignalLog.EarlyReplyVersionMismatchDiscarded(
                _logger,
                discarded.WorkflowId,
                discarded.WaitJobId,
                discarded.SignalName,
                discarded.ExpectedVersion,
                discarded.ActualVersion
            );
        }

        if (result.EarliestWakeAt is { } wake)
        {
            _jobsHostScheduler.RestartIfNeeded(wake);
        }
    }

    private sealed record SignalCommittedSignal(JobsManager Manager, JobSignalSendResult Result)
        : JobsPostCommitSignal($"signal:{Result.Outcome}")
    {
        public override Task RunAsync(DateTimeOffset now, CancellationToken cancellationToken)
        {
            Manager._ApplySignalSideEffects(Result);
            return Task.CompletedTask;
        }
    }

    private sealed record WorkflowExpiredSignalsCommittedSignal(
        JobsManager Manager,
        IReadOnlyList<ExpiredUnmatchedSignalReply> ExpiredReplies
    ) : JobsPostCommitSignal($"workflow-expired-signals:{ExpiredReplies.Count}")
    {
        public override Task RunAsync(DateTimeOffset now, CancellationToken cancellationToken)
        {
            Manager._ReportExpiredUnmatchedReplies(ExpiredReplies);
            return Task.CompletedTask;
        }
    }

    private static bool _ContainsWait(TimeJobEntity root)
    {
        var pending = new Stack<TimeJobEntity>();
        pending.Push(root);
        while (pending.TryPop(out var node))
        {
            if (JobContract.IsWorkflowWaitFunction(node.Function))
            {
                return true;
            }

            foreach (var child in node.Children)
            {
                pending.Push(child);
            }
        }

        return false;
    }

    private async Task<TimeJobEntity> _AddWorkflowCoreAsync(
        TimeJobEntity root,
        string? workflowName,
        IReadOnlyList<PendingStaticCompensation> staticCompensations,
        TimeSpan? deadlineDuration,
        DateTimeOffset? deadlineAt,
        IUnitOfWork? unitOfWork,
        CancellationToken cancellationToken
    )
    {
        var containsWait = _ContainsWait(root);
        var coordinated = _TryCaptureCoordinatedContext(
            unitOfWork,
            root.Function,
            containsWait ? CoordinatedContextValidation.Signal : CoordinatedContextValidation.None
        );
        using var scheduleActivity = JobsDiagnostics.StartSchedule(JobType.TimeJob, root.Function);
        var traceParent = JobTraceParent.Capture(scheduleActivity);
        var now = timeProvider.GetUtcNow();
        _StampTimeJobTree(root, now, assignIds: true, traceParent);
        scheduleActivity?.SetTag("headless.job.id", root.Id.ToString());

        var tenantSnapshot = _SnapshotTreeTenants([root]);
        var persisted = false;

        try
        {
            await _RunSchedulePipelineAsync(root, cancellationToken).ConfigureAwait(false);
            _RejectReservedWorkflowFieldsOnTree(root, allowStepMetadata: true);
            _StampTimeJobTree(root, now, assignIds: false, traceParent);
            _ResolveChainTenants(root);

            if (!_functionRegistry.Functions.ContainsKey(root.Function))
            {
                throw new JobValidationException($"Cannot find a registered job with identity {root.Function}");
            }

            _EnsureValidRetries(root);
            _EnsureValidJoinGroups(root);
            _EnsureWorkflowSingleTenantScope(root);
            _EnsureWorkflowRequestBounds(root);

            var workflowId = root.Id;
            _StampWorkflowId(root, workflowId);

            var violationAction = root.SchedulePolicyViolationAction;
            await _AdmitAsync(root, delay: null, coordinated, keyed: false, cancellationToken).ConfigureAwait(false);
            var skippedByPolicy =
                violationAction == SchedulePolicyViolationAction.Skip && root.Status == JobStatus.Skipped;

            var dueTimes = new RelativeDueTimes();
            _ResolveRootDueTime(root, TimeSpan.Zero, dueTimes);
            _StoreScheduledTimesInUtc(root);
            _FreezeAuthoredScheduledTimes(root);
            _LinkJoinGroups(root, TimeSpan.Zero, dueTimes);

            var instance = new JobWorkflowInstanceEntity
            {
                Id = workflowId,
                Name = workflowName ?? root.Function,
                RootFunction = root.Function,
                Status = JobWorkflowStatus.Running,
                Revision = 1,
                EndReason = null,
                DeadlineAt = deadlineAt?.ToUniversalTime(),
                CurrentCompensationRound = 0,
                TenantId = root.TenantId,
                CorrelationId = root.CorrelationId,
                RetentionSeconds = _workflowRetentionSeconds,
                PurgeAfter = null,
                CreatedAt = now,
                CompletedAt = null,
            };

            var descriptors = new List<JobCompensationDescriptorEntity>(staticCompensations.Count);
            for (var i = 0; i < staticCompensations.Count; i++)
            {
                var entry = staticCompensations[i];
                var descriptor = entry.Descriptor;
                descriptor.Id = guidGenerator.Create();
                descriptor.WorkflowId = workflowId;
                descriptor.StepId = entry.Step.Id;
                descriptor.Culture ??= entry.Step.Culture;
                descriptor.UICulture ??= entry.Step.UICulture;
                descriptor.CreatedAt = now;
                descriptors.Add(descriptor);
            }

            var completionJob = _CreateWorkflowCompletionJob(root, guidGenerator.Create(), traceParent, now);

            if (completionJob.ScheduledAt is null)
            {
                dueTimes.Add(completionJob.Id, TimeSpan.Zero);
            }

            // A skipped workflow is stored already ended: no step runs, so nothing is left to compensate.
            if (skippedByPolicy)
            {
                instance.Status = JobWorkflowStatus.Skipped;
                instance.EndReason = JobWorkflowEndReason.SchedulePolicy;
                instance.CompletedAt = now;
                instance.PurgeAfter = instance.RetentionSeconds is { } retention ? now.AddSeconds(retention) : null;
                descriptors.Clear();
                _SkipTree(completionJob, root.SkippedReason!, now);
            }

            var seeder = dueTimes.Seeder;

            if (coordinated is { } context)
            {
                _PrepareCoordinatedWrite(context);
                var seedResult = await context
                    .Writer.WriteWorkflowAsync(
                        instance,
                        root,
                        completionJob,
                        descriptors,
                        deadlineDuration,
                        seeder,
                        context.Relational,
                        cancellationToken
                    )
                    .ConfigureAwait(false);

                persisted = true;

                var persistedDeadlineAt = seedResult.WorkflowDeadlineAt ?? instance.DeadlineAt;
                Guid[] timeJobIds = [.. _WrittenTimeJobIds([root]), completionJob.Id];
                _SignalOnCommit(
                    context,
                    new TimeJobsCommittedSignal(this, [_CaptureDue(root, dueTimes, persistedDeadlineAt)]),
                    JobChangeKind.TimeJob,
                    timeJobIds,
                    workflowInstanceId: instance.Id
                );

                if (seedResult.ReplacedExpiredSignalReplies is { Count: > 0 } expiredOnCoordinated)
                {
                    _SignalOnCommit(
                        context.UnitOfWork,
                        new WorkflowExpiredSignalsCommittedSignal(this, expiredOnCoordinated)
                    );
                }

                return root;
            }

            var directSeedResult = await persistenceProvider
                .AddWorkflowAsync(
                    instance,
                    root,
                    completionJob,
                    descriptors,
                    deadlineDuration,
                    seeder,
                    cancellationToken
                )
                .ConfigureAwait(false);

            persisted = true;

            _ReportExpiredUnmatchedReplies(directSeedResult.ReplacedExpiredSignalReplies);

            var directDeadlineAt = directSeedResult.WorkflowDeadlineAt ?? instance.DeadlineAt;
            await _RunDirectTimeJobSideEffectsAsync([_CaptureDue(root, dueTimes, directDeadlineAt)], cancellationToken)
                .ConfigureAwait(false);

            return root;
        }
        finally
        {
            if (!persisted)
            {
                _RestoreTreeTenants(tenantSnapshot);
            }
        }
    }

    private async Task _TryNotifyWorkflowChangedAsync(Guid workflowId)
    {
        try
        {
            await notificationHubSender.WorkflowChangedNotifyAsync(workflowId).ConfigureAwait(false);
        }
#pragma warning disable CA1031 // Notification failure must never abort a committed workflow change; change readers recover.
        catch (Exception exception)
#pragma warning restore CA1031
        {
            _logger.LogRemovalNotificationFailed(exception, "Workflow change", workflowId);
        }
    }

    private static void _StampWorkflowId(TimeJobEntity root, Guid workflowId)
    {
        var pending = new Stack<TimeJobEntity>();
        pending.Push(root);

        while (pending.TryPop(out var node))
        {
            node.WorkflowId = workflowId;

            foreach (var child in node.Children)
            {
                pending.Push(child);
            }
        }
    }

    private static void _FreezeAuthoredScheduledTimes(TimeJobEntity root)
    {
        var pending = new Stack<TimeJobEntity>();
        pending.Push(root);

        while (pending.TryPop(out var node))
        {
            if (node.ScheduledAt is { } authored)
            {
                node.AuthoredScheduledAt ??= authored;
            }

            foreach (var child in node.Children)
            {
                pending.Push(child);
            }
        }
    }

    private static void _EnsureWorkflowSingleTenantScope(TimeJobEntity root)
    {
        var errors = new List<string>();
        var pending = new Stack<TimeJobEntity>();
        foreach (var child in root.Children)
        {
            pending.Push(child);
        }

        while (pending.TryPop(out var node))
        {
            if (!string.Equals(node.TenantId, root.TenantId, StringComparison.Ordinal))
            {
                errors.Add(
                    $"Workflow step '{node.Function}' resolves to a different tenant scope than the workflow root '{root.Function}'; every step in a workflow must share the root's resolved tenant."
                );
            }

            foreach (var child in node.Children)
            {
                pending.Push(child);
            }
        }

        if (errors.Count != 0)
        {
            throw new JobValidationException(errors);
        }
    }

    private void _EnsureWorkflowRequestBounds(TimeJobEntity root)
    {
        var pending = new Stack<TimeJobEntity>();
        pending.Push(root);

        while (pending.TryPop(out var node))
        {
            if (node.Request is { Length: > 0 } payload)
            {
                JobsHelper.EnsureStoredRequestWithinLimit(payload, _maxRequestBytes);
            }

            foreach (var child in node.Children)
            {
                pending.Push(child);
            }
        }
    }

    private static void _RejectReservedWorkflowFieldsOnTree(TimeJobEntity root, bool allowStepMetadata = false)
    {
        var visited = new HashSet<TimeJobEntity>(ReferenceEqualityComparer.Instance);
        var pending = new Stack<TimeJobEntity>();
        pending.Push(root);

        while (pending.TryPop(out var node))
        {
            if (!visited.Add(node))
            {
                continue;
            }

            if (node.WorkflowId is not null)
            {
                throw TimeJobEditGuard.WorkflowIdCallerSuppliedRefused();
            }

            if (JobContract.IsWorkflowCompletionFunction(node.Function))
            {
                throw new JobValidationException(
                    $"Job function '{JobContract.WorkflowCompletionFunction}' is reserved for internal workflow completion and cannot be enqueued directly."
                );
            }

            if (!allowStepMetadata && JobContract.IsWorkflowWaitFunction(node.Function))
            {
                throw new JobValidationException(
                    $"Job function '{JobContract.WorkflowWaitFunction}' is reserved for internal workflow waits and cannot be enqueued directly."
                );
            }

            if (allowStepMetadata)
            {
                ChainRunConditionRules.ValidateWorkflowStepMetadata(
                    node.Function,
                    node.StepName,
                    node.ResultName,
                    node.ResultVersion,
                    node.SelectedDecisionPath,
                    node.DecisionPath,
                    node.DeclaredDecisionPaths,
                    static message => new JobValidationException(message),
                    node.SignalName,
                    node.SignalVersion,
                    node.SignalOccurrence,
                    node.WaitTimeoutTicks,
                    node.WaitArmedAt,
                    node.ScheduledAt,
                    node.JoinId,
                    node.JoinPolicy
                );
            }
            else if (TimeJobEditGuard.HasCallerSuppliedWorkflowMetadataOnCreate(node))
            {
                throw TimeJobEditGuard.WorkflowMetadataCallerSuppliedRefused();
            }

            foreach (var child in node.Children)
            {
                pending.Push(child);
            }
        }
    }
}
