// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using Headless;
using Headless.Jobs;
using Headless.Jobs.BackgroundServices;
using Headless.Jobs.Managers;
using Headless.Primitives;
using Headless.Reliability;
using Headless.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

/// <summary>Cross-store conformance suite for recurring definitions that start a workflow.</summary>
public static class JobsRecurringWorkflowScenarios
{
    private const string _EveryYear = "0 0 0 1 1 *";
    private const string _EverySecond = "* * * * * *";
    private static readonly TimeSpan _WaitBudget = TimeSpan.FromSeconds(30);

    // wall-clock: the stores compare the rows these scenarios write against their real clock.
    private static DateTimeOffset _Now() => DateTimeOffset.UtcNow;

    /// <summary>
    /// A scheduled firing starts one workflow, later firings are skipped while it is unfinished, and nothing that
    /// would start it twice or orphan it is accepted. <paramref name="services" /> must run the job background services.
    /// </summary>
    public static async Task ScheduledFiringScenarioAsync(IServiceProvider services, CancellationToken ct)
    {
        var scheduler = services.GetRequiredService<IJobScheduler>();
        var store = services.GetRequiredService<IJobPersistenceProvider>();
        var key = Guid.NewGuid().ToString("N");
        var gate = RecurringWorkflowTestModule.Gate(key);

        var cronJobId = await scheduler.ScheduleRecurringAsync(
            _Workflow(key),
            _EverySecond,
            new RecurringJobOptions { OnOverlap = CronOverlapPolicy.Skip },
            ct
        );

        await gate.Entered.Task.WaitAsync(_WaitBudget, ct);

        var occurrences = await _WaitForOccurrencesAsync(
            store,
            cronJobId,
            x => x.Any(o => o.Status == JobStatus.Skipped),
            ct
        );
        var receipt = occurrences.Should().ContainSingle(x => x.WorkflowInstanceId != null).Subject;
        receipt.IsWorkflowOccurrence.Should().BeTrue();
        receipt.Status.Should().Be(JobStatus.Succeeded);
        var skipped = occurrences.First(x => x.Status == JobStatus.Skipped);
        skipped.IsWorkflowOccurrence.Should().BeTrue();

        (await store.HasUnfinishedRecurringWorkflowAsync(cronJobId, ct)).Should().BeTrue();
        (await store.RemoveIdleCronJobAsync(cronJobId, ct)).Should().BeNull();
        (await scheduler.RequeueOccurrenceAsync(receipt.Id, ct)).Should().Be(JobRequeueOutcome.RecurringWorkflow);
        (await scheduler.RequeueOccurrenceAsync(skipped.Id, ct)).Should().Be(JobRequeueOutcome.RecurringWorkflow);
        (await _RunNowAsync(services, cronJobId, ct)).Outcome.Should().Be(RecurringWorkflowRunNowOutcome.Overlap);

        (await store.PauseCronJobAsync(cronJobId, _Now(), ct)).Should().NotBeNull();
        gate.Release.TrySetResult();
        await _WaitForWorkflowAsync(scheduler, receipt.WorkflowInstanceId!.Value, ct);

        (await store.HasUnfinishedRecurringWorkflowAsync(cronJobId, ct)).Should().BeFalse();
        var (outcome, startedWorkflowId) = await _RunNowAsync(services, cronJobId, ct);
        outcome.Should().Be(RecurringWorkflowRunNowOutcome.Started);
        await _WaitForWorkflowAsync(scheduler, startedWorkflowId, ct);
    }

    /// <summary>
    /// A firing's workflow finishes when no single worker may run all of its steps. <paramref name="services" /> must
    /// belong to a host filtered to the first step, beside a running host filtered to the second.
    /// </summary>
    public static async Task SplitRolesScenarioAsync(IServiceProvider services, CancellationToken ct)
    {
        var scheduler = services.GetRequiredService<IJobScheduler>();
        var store = services.GetRequiredService<IJobPersistenceProvider>();

        var cronJobId = await scheduler.ScheduleRecurringAsync(
            _Workflow(Guid.NewGuid().ToString("N")),
            _EverySecond,
            new RecurringJobOptions { OnOverlap = CronOverlapPolicy.Skip },
            ct
        );

        var occurrences = await _WaitForOccurrencesAsync(
            store,
            cronJobId,
            x => x.Any(o => o.WorkflowInstanceId != null),
            ct
        );
        (await store.PauseCronJobAsync(cronJobId, _Now(), ct)).Should().NotBeNull();

        await _WaitForWorkflowAsync(
            scheduler,
            occurrences.First(x => x.WorkflowInstanceId != null).WorkflowInstanceId!.Value,
            ct
        );
    }

    /// <summary>
    /// Run now and coalesced recovery each write the receipt and its workflow together. <paramref name="services" />
    /// must run no job background services, so nothing else touches the rows.
    /// </summary>
    public static async Task StoreWritesScenarioAsync(IServiceProvider services, CancellationToken ct)
    {
        var scheduler = services.GetRequiredService<IJobScheduler>();
        var store = services.GetRequiredService<IJobPersistenceProvider>();

        // Run now writes a receipt and a running workflow, and a second one is refused while it is unfinished.
        {
            var cronJobId = await scheduler.ScheduleRecurringAsync(
                _Workflow(Guid.NewGuid().ToString("N")),
                _EveryYear,
                new RecurringJobOptions { OnOverlap = CronOverlapPolicy.Skip },
                ct
            );

            var (outcome, workflowId) = await _RunNowAsync(services, cronJobId, ct);

            outcome.Should().Be(RecurringWorkflowRunNowOutcome.Started);
            var receipt = (await _ReadOccurrencesAsync(store, cronJobId, ct)).Should().ContainSingle().Subject;
            receipt.WorkflowInstanceId.Should().Be(workflowId);
            receipt.IsWorkflowOccurrence.Should().BeTrue();
            receipt.Status.Should().Be(JobStatus.Succeeded);
            var run = await scheduler.GetWorkflowAsync(workflowId, ct);
            run!.Status.Should().Be(JobWorkflowStatus.Running);
            (await _RunNowAsync(services, cronJobId, ct)).Outcome.Should().Be(RecurringWorkflowRunNowOutcome.Overlap);
            (await _ReadOccurrencesAsync(store, cronJobId, ct)).Should().ContainSingle();
        }

        // A recovery pass starts one workflow for the whole backlog; a stale pass writes nothing.
        {
            var cronJobId = await scheduler.ScheduleRecurringAsync(
                _Workflow(Guid.NewGuid().ToString("N")),
                _EveryYear,
                new RecurringJobOptions { OnMissedRun = MissedRunPolicy.Coalesce },
                ct
            );
            var definition = (await store.GetCronJobByIdAsync(cronJobId, ct))!;
            var due = definition.NextDueAt;
            var workflow = _Assemble(services, definition, _Now());
            var request = new CronRecoveryRequest
            {
                CronJobId = cronJobId,
                ObservedReconciledThrough = definition.ReconciledThrough,
                ObservedNextDueAt = due,
                ExpectedScheduleRevision = definition.ScheduleRevision,
                RecoveredThrough = due,
                NextDueAt = due.AddYears(1),
                EvaluationFingerprint = definition.EvaluationFingerprint!,
                BoundedProgressThrough = due,
                NextDueAfterBoundedProgress = due.AddYears(1),
                EvaluationSaturated = false,
                Policy = MissedRunPolicy.Coalesce,
                EarliestMissedAt = due,
                MissedInstants = [due],
                CoalescedOccurrenceId = services.GetRequiredService<IGuidGenerator>().Create(),
                AuditAt = _Now(),
                Workflow = workflow,
            };

            var recovery = await store.ApplyCronRecoveryAsync(request, ct);

            recovery!.CoalescedRun!.WorkflowInstanceId.Should().Be(workflow.Instance.Id);
            var receipt = (await _ReadOccurrencesAsync(store, cronJobId, ct)).Should().ContainSingle().Subject;
            receipt.IsWorkflowOccurrence.Should().BeTrue();
            receipt.Status.Should().Be(JobStatus.Succeeded);
            (await scheduler.GetWorkflowAsync(workflow.Instance.Id, ct)).Should().NotBeNull();

            var stale = _Assemble(services, definition, _Now());
            (await store.ApplyCronRecoveryAsync(request with { Workflow = stale }, ct)).Should().BeNull();
            (await scheduler.GetWorkflowAsync(stale.Instance.Id, ct)).Should().BeNull();
        }

        // A recovery that finds the previous workflow unfinished records a skip and starts nothing.
        {
            var cronJobId = await scheduler.ScheduleRecurringAsync(
                _Workflow(Guid.NewGuid().ToString("N")),
                _EveryYear,
                new RecurringJobOptions { OnMissedRun = MissedRunPolicy.Coalesce, OnOverlap = CronOverlapPolicy.Skip },
                ct
            );
            (await _RunNowAsync(services, cronJobId, ct)).Outcome.Should().Be(RecurringWorkflowRunNowOutcome.Started);
            var definition = (await store.GetCronJobByIdAsync(cronJobId, ct))!;
            var due = definition.NextDueAt;
            var workflow = _Assemble(services, definition, _Now());

            await store.ApplyCronRecoveryAsync(
                new CronRecoveryRequest
                {
                    CronJobId = cronJobId,
                    ObservedReconciledThrough = definition.ReconciledThrough,
                    ObservedNextDueAt = due,
                    ExpectedScheduleRevision = definition.ScheduleRevision,
                    RecoveredThrough = due,
                    NextDueAt = due.AddYears(1),
                    EvaluationFingerprint = definition.EvaluationFingerprint!,
                    BoundedProgressThrough = due,
                    NextDueAfterBoundedProgress = due.AddYears(1),
                    EvaluationSaturated = false,
                    Policy = MissedRunPolicy.Coalesce,
                    EarliestMissedAt = due,
                    MissedInstants = [due],
                    CoalescedOccurrenceId = services.GetRequiredService<IGuidGenerator>().Create(),
                    AuditAt = _Now(),
                    Workflow = workflow,
                },
                ct
            );

            (await scheduler.GetWorkflowAsync(workflow.Instance.Id, ct)).Should().BeNull();
            var skipped = (await _ReadOccurrencesAsync(store, cronJobId, ct))
                .Should()
                .ContainSingle(x => x.Status == JobStatus.Skipped)
                .Subject;

            // A bulk requeue must not reach a row the single requeue refuses.
            JobRequeueRules.RequeueableCronJobOccurrence().Compile()(skipped).Should().BeFalse();
            var scope = new JobOperationScope
            {
                Kind = JobOperationKind.Requeue,
                Query = new JobRunQuery(),
                HighWaterMark = (await store.GetLatestChangeMarkerAsync(ct))!.Value,
                ConfirmedAt = _Now(),
            };
            var chunk = await store.ReadJobOperationScopeAsync(scope, after: null, chunkSize: 100, ct);
            chunk.Targets.Should().BeEmpty();
        }
    }

    /// <summary>
    /// A store write whose workflow cannot be stored leaves no occurrence a worker could claim. For a store with no
    /// transaction to roll back; <paramref name="services" /> must run no job background services, and
    /// <paramref name="advanceTo" /> moves the store's clock.
    /// </summary>
    public static async Task FailedStartScenarioAsync(
        IServiceProvider services,
        Action<DateTimeOffset> advanceTo,
        CancellationToken ct
    )
    {
        var scheduler = services.GetRequiredService<IJobScheduler>();
        var store = services.GetRequiredService<IJobPersistenceProvider>();
        var cronJobId = await scheduler.ScheduleRecurringAsync(
            _Workflow(Guid.NewGuid().ToString("N")),
            _EveryYear,
            new RecurringJobOptions { OnMissedRun = MissedRunPolicy.Coalesce, OnOverlap = CronOverlapPolicy.Allow },
            ct
        );
        var definition = (await store.GetCronJobByIdAsync(cronJobId, ct))!;
        var due = definition.NextDueAt;

        // Storing the same workflow a second time is refused.
        var workflow = _Assemble(services, definition, _Now());
        var first = new CronJobOccurrenceEntity
        {
            Id = services.GetRequiredService<IGuidGenerator>().Create(),
            CronJobId = cronJobId,
        };
        await store.MaterializeRunNowRecurringWorkflowAsync(first, workflow, definition.ScheduleRevision, ct);

        var recover = () =>
            store.ApplyCronRecoveryAsync(
                new CronRecoveryRequest
                {
                    CronJobId = cronJobId,
                    ObservedReconciledThrough = definition.ReconciledThrough,
                    ObservedNextDueAt = due,
                    ExpectedScheduleRevision = definition.ScheduleRevision,
                    RecoveredThrough = due,
                    NextDueAt = due.AddYears(1),
                    EvaluationFingerprint = definition.EvaluationFingerprint!,
                    BoundedProgressThrough = due,
                    NextDueAfterBoundedProgress = due.AddYears(1),
                    EvaluationSaturated = false,
                    Policy = MissedRunPolicy.Coalesce,
                    EarliestMissedAt = due,
                    MissedInstants = [due],
                    CoalescedOccurrenceId = services.GetRequiredService<IGuidGenerator>().Create(),
                    AuditAt = _Now(),
                    Workflow = workflow,
                },
                ct
            );
        await recover.Should().ThrowAsync<InvalidOperationException>();

        advanceTo(due);
        var fire = () =>
            store.MaterializeCronScheduleOccurrenceAsync(
                new CronScheduleMaterialization
                {
                    Advance = new CronScheduleAdvance
                    {
                        CronJobId = cronJobId,
                        ObservedReconciledThrough = definition.ReconciledThrough,
                        ObservedNextDueAt = due,
                        ExpectedScheduleRevision = definition.ScheduleRevision,
                        ReconciledThrough = due,
                        NextDueAt = due.AddYears(1),
                    },
                    ScheduledAt = due,
                    Workflow = workflow,
                },
                ct
            );
        await fire.Should().ThrowAsync<InvalidOperationException>();

        (await _ReadOccurrencesAsync(store, cronJobId, ct)).Should().ContainSingle(x => x.Id == first.Id);
    }

    /// <summary>
    /// A paused definition resumes and an edited schedule is stored, neither leaving an ordinary occurrence behind, and
    /// an edit a firing would ignore is refused. <paramref name="services" /> must run no job background services.
    /// </summary>
    public static async Task ScheduleControlScenarioAsync(IServiceProvider services, CancellationToken ct)
    {
        var scheduler = services.GetRequiredService<IJobScheduler>();
        var store = services.GetRequiredService<IJobPersistenceProvider>();
        var manager = services.GetRequiredService<ICronJobManager>();
        var cronJobId = await scheduler.ScheduleRecurringAsync(
            _Workflow(Guid.NewGuid().ToString("N")),
            _EveryYear,
            cancellationToken: ct
        );

        (await scheduler.PauseCronAsync(cronJobId, ct)).Should().BeTrue();
        (await scheduler.ResumeCronAsync(cronJobId, ct)).Should().BeTrue();
        var resumed = (await store.GetCronJobByIdAsync(cronJobId, ct))!;
        resumed.IsPaused.Should().BeFalse();

        resumed.Expression = "0 0 0 1 6 *";
        var updated = await manager.UpdateAsync(resumed, ct);

        updated.IsSucceeded.Should().BeTrue();
        updated.AffectedRows.Should().Be(1);
        var stored = (await store.GetCronJobByIdAsync(cronJobId, ct))!;
        stored.Expression.Should().Be("0 0 0 1 6 *");
        stored.NextDueAt.Month.Should().Be(6);
        (await _ReadOccurrencesAsync(store, cronJobId, ct)).Should().BeEmpty();

        stored.Culture = "ar-EG";
        (await manager.UpdateAsync(stored, ct)).IsSucceeded.Should().BeFalse();

        var reread = (await store.GetCronJobByIdAsync(cronJobId, ct))!;
        reread.UICulture = "ar-EG";
        (await manager.UpdateAsync(reread, ct)).IsSucceeded.Should().BeFalse();

        // Only a seed writes the stored workflow: a store update from an entity without one keeps it.
        var edit = (await store.GetCronJobByIdAsync(cronJobId, ct))!;
        var hash = edit.WorkflowTemplateHash;
        edit.WorkflowTemplate = null;
        edit.WorkflowTemplateHash = null;
        (await store.UpdateCronJobsAsync([edit], ct)).Should().Be(1);
        var afterUpdate = (await store.GetCronJobByIdAsync(cronJobId, ct))!;
        afterUpdate.WorkflowTemplate.Should().NotBeNull();
        afterUpdate.WorkflowTemplateHash.Should().Be(hash);

        var atomic = await store.UpdateCronJobsAtomicallyAsync(
            [new CronJobAtomicUpdate(edit, afterUpdate.ScheduleRevision, NextOccurrenceFactory: null)],
            _Now(),
            ct
        );
        atomic.Should().NotBeNull();
        var afterAtomic = (await store.GetCronJobByIdAsync(cronJobId, ct))!;
        afterAtomic.WorkflowTemplate.Should().NotBeNull();
        afterAtomic.WorkflowTemplateHash.Should().Be(hash);
    }

    /// <summary>
    /// Under Skip, a workflow that failed compensation blocks the next start, a recovery over an unfinished workflow
    /// records a skip, and a failed workflow cannot be retried beside a newer one. <paramref name="services" /> must
    /// run the job background services.
    /// </summary>
    public static async Task OverlapStatesScenarioAsync(IServiceProvider services, CancellationToken ct)
    {
        var scheduler = services.GetRequiredService<IJobScheduler>();
        var store = services.GetRequiredService<IJobPersistenceProvider>();
        var skip = new RecurringJobOptions { OnOverlap = CronOverlapPolicy.Skip };

        // A retry is judged like a firing.
        {
            var key = Guid.NewGuid().ToString("N");
            var gate = RecurringWorkflowTestModule.Gate(key);
            gate.FailuresLeft = 1;
            var builder = JobWorkflow.Start(new RecurringFirstArgs(key));
            builder.Root.Then(new RecurringSecondArgs(key));
            var cronJobId = await scheduler.ScheduleRecurringAsync(builder.Build(), _EveryYear, skip, ct);

            var (_, failedId) = await _RunNowAsync(services, cronJobId, ct);
            var failed = await _WaitForStatusAsync(scheduler, failedId, JobWorkflowStatus.Failed, ct);
            var (outcome, newerId) = await _RunNowAsync(services, cronJobId, ct);
            outcome.Should().Be(RecurringWorkflowRunNowOutcome.Started);
            await gate.Entered.Task.WaitAsync(_WaitBudget, ct);
            var repair = new JobWorkflowRepair
            {
                ExpectedRevision = failed.Revision,
                Actor = "conformance",
                Reason = "retry beside a newer run",
            };

            (await scheduler.RetryWorkflowAsync(failedId, repair, ct)).Should().BeFalse();
            (await scheduler.GetWorkflowAsync(failedId, ct))!
                .AvailableActions.Should()
                .NotHaveFlag(JobWorkflowActions.Retry, "an action that would be refused is not offered");

            gate.Release.TrySetResult();
            await _WaitForWorkflowAsync(scheduler, newerId, ct);
            (await scheduler.GetWorkflowAsync(failedId, ct))!
                .AvailableActions.Should()
                .HaveFlag(JobWorkflowActions.Retry);
            (await scheduler.RetryWorkflowAsync(failedId, repair, ct)).Should().BeTrue();
            await _WaitForWorkflowAsync(scheduler, failedId, ct);
        }

        // A definition that allows overlap retries beside a newer run.
        {
            var key = Guid.NewGuid().ToString("N");
            var gate = RecurringWorkflowTestModule.Gate(key);
            gate.FailuresLeft = 1;
            var builder = JobWorkflow.Start(new RecurringFirstArgs(key));
            builder.Root.Then(new RecurringSecondArgs(key));
            var cronJobId = await scheduler.ScheduleRecurringAsync(
                builder.Build(),
                _EveryYear,
                new RecurringJobOptions { OnOverlap = CronOverlapPolicy.Allow },
                ct
            );

            var (_, failedId) = await _RunNowAsync(services, cronJobId, ct);
            var failed = await _WaitForStatusAsync(scheduler, failedId, JobWorkflowStatus.Failed, ct);
            var (_, newerId) = await _RunNowAsync(services, cronJobId, ct);
            await gate.Entered.Task.WaitAsync(_WaitBudget, ct);

            var accepted = await scheduler.RetryWorkflowAsync(
                failedId,
                new JobWorkflowRepair
                {
                    ExpectedRevision = failed.Revision,
                    Actor = "conformance",
                    Reason = "retry beside a newer run",
                },
                ct
            );

            accepted.Should().BeTrue();
            gate.Release.TrySetResult();
            await _WaitForWorkflowAsync(scheduler, newerId, ct);
            await _WaitForWorkflowAsync(scheduler, failedId, ct);
        }

        // A compensation that failed leaves the workflow unfinished until someone resolves it.
        {
            var key = Guid.NewGuid().ToString("N");
            var gate = RecurringWorkflowTestModule.Gate(key);
            gate.FailuresLeft = 1;
            gate.FailCompensation = true;
            var cronJobId = await scheduler.ScheduleRecurringAsync(_Workflow(key), _EveryYear, skip, ct);

            var (_, workflowId) = await _RunNowAsync(services, cronJobId, ct);
            await _WaitForStatusAsync(scheduler, workflowId, JobWorkflowStatus.CompensationFailed, ct);

            (await store.HasUnfinishedRecurringWorkflowAsync(cronJobId, ct)).Should().BeTrue();
            (await _RunNowAsync(services, cronJobId, ct)).Outcome.Should().Be(RecurringWorkflowRunNowOutcome.Overlap);
            (await store.RemoveIdleCronJobAsync(cronJobId, ct)).Should().BeNull();
        }

        // A cancelled workflow is final, but a step still running keeps the definition in flight.
        {
            var key = Guid.NewGuid().ToString("N");
            var gate = RecurringWorkflowTestModule.Gate(key);
            gate.IgnoreCancellation = true;
            var cronJobId = await scheduler.ScheduleRecurringAsync(_Workflow(key), _EveryYear, skip, ct);

            var (_, workflowId) = await _RunNowAsync(services, cronJobId, ct);
            await gate.Entered.Task.WaitAsync(_WaitBudget, ct);
            (await scheduler.CancelWorkflowAsync(workflowId, ct)).Should().BeTrue();

            (await store.HasUnfinishedRecurringWorkflowAsync(cronJobId, ct)).Should().BeTrue();
            (await _RunNowAsync(services, cronJobId, ct)).Outcome.Should().Be(RecurringWorkflowRunNowOutcome.Overlap);

            gate.Release.TrySetResult();
        }
    }

    /// <summary>
    /// Concurrent starts of one definition that forbids overlap produce one workflow, and the overlap read never
    /// deadlocks against the writes that finish the previous one. <paramref name="services" /> must run no job
    /// background services.
    /// </summary>
    public static async Task ConcurrentStartsScenarioAsync(IServiceProvider services, CancellationToken ct)
    {
        var scheduler = services.GetRequiredService<IJobScheduler>();
        var cronJobId = await scheduler.ScheduleRecurringAsync(
            _Workflow(Guid.NewGuid().ToString("N")),
            _EveryYear,
            new RecurringJobOptions { OnOverlap = CronOverlapPolicy.Skip },
            ct
        );
        var running = Guid.Empty;

        for (var round = 0; round < 5; round++)
        {
            var previous = running;
            var cancel = previous == Guid.Empty ? Task.CompletedTask : scheduler.CancelWorkflowAsync(previous, ct);
            var starts = Enumerable
                .Range(0, 8)
                .Select(_ => Task.Run(() => _RunNowAsync(services, cronJobId, ct), ct))
                .ToArray();

            await cancel;
            var results = await Task.WhenAll(starts);
            var started = results.Where(x => x.Outcome == RecurringWorkflowRunNowOutcome.Started).ToArray();

            started.Length.Should().BeLessThanOrEqualTo(1);

            if (started.Length == 0)
            {
                // Every start read the previous workflow before its cancellation committed.
                var (outcome, workflowId) = await _RunNowAsync(services, cronJobId, ct);
                outcome.Should().Be(RecurringWorkflowRunNowOutcome.Started);
                running = workflowId;
            }
            else
            {
                running = started[0].WorkflowInstanceId;
            }
        }
    }

    /// <summary>Starts one workflow of <paramref name="definition" /> and leaves it unfinished.</summary>
    public static async Task StartUnfinishedRunAsync(
        IServiceProvider services,
        CronJobEntity definition,
        CancellationToken ct
    )
    {
        (await _RunNowAsync(services, definition.Id, ct)).Outcome.Should().Be(RecurringWorkflowRunNowOutcome.Started);
    }

    /// <summary>
    /// A declaration removed while its workflow runs is retired rather than deleted. <paramref name="services" /> must
    /// declare no recurring workflow and use the store <paramref name="definition" /> was seeded into. Call
    /// <see cref="StartUnfinishedRunAsync" /> before that host starts, because starting it may already seed.
    /// </summary>
    public static async Task AssertRetiredAsync(
        IServiceProvider services,
        CronJobEntity definition,
        CancellationToken ct
    )
    {
        await services.GetRequiredService<JobsSeeder>().SeedAsync(ct);

        var store = services.GetRequiredService<IJobPersistenceProvider>();
        var retired = await store.GetCronJobByIdAsync(definition.Id, ct);
        retired.Should().NotBeNull();
        retired!.IsPaused.Should().BeTrue();
        retired.InitIdentifier.Should().Contain(":retired:");
    }

    /// <summary>The key a code-seeded definition is declared under.</summary>
    public const string SeedKey = "recurring-workflow-conformance";

    public static void Seed(JobsOptionsBuilder jobs, int version)
    {
        jobs.AddModule<RecurringWorkflowTestModule>();
        jobs.SeedRecurringWorkflow(SeedKey, _Workflow($"seed-v{version}"), _EveryYear);
    }

    /// <summary>Seeds the store from <paramref name="services" />' declaration and returns the stored definition.</summary>
    public static async Task<CronJobEntity> SeedAsync(IServiceProvider services, CancellationToken ct)
    {
        await services.GetRequiredService<JobsSeeder>().SeedAsync(ct);
        var store = services.GetRequiredService<IJobPersistenceProvider>();
        var rows = await store.GetCronJobsAsync(x => x.InitIdentifier != null, ct);
        var definition = rows.Should()
            .ContainSingle(x => x.InitIdentifier!.EndsWith(SeedKey, StringComparison.Ordinal))
            .Subject;
        definition.WorkflowTemplate.Should().NotBeNull();
        definition.WorkflowTemplateHash.Should().NotBeNullOrEmpty();

        return definition;
    }

    private static JobWorkflow _Workflow(string key)
    {
        var builder = JobWorkflow.Start(new RecurringFirstArgs(key));
        builder
            .Root.CompensateWith(new RecurringUndoArgs(key), new JobCompensationOptions { Retries = 0 })
            .Then(new RecurringSecondArgs(key));

        return builder.Build();
    }

    private static RecurringWorkflowRun _Assemble(
        IServiceProvider services,
        CronJobEntity definition,
        DateTimeOffset now
    )
    {
        return JobsManager.AssembleRecurringWorkflow(
            definition,
            RecurringWorkflowTemplate.Deserialize(definition.WorkflowTemplate!),
            rootDueAt: null,
            now,
            traceParent: null,
            services.GetRequiredService<IGuidGenerator>(),
            retentionSeconds: null
        );
    }

    private static async Task<(RecurringWorkflowRunNowOutcome Outcome, Guid WorkflowInstanceId)> _RunNowAsync(
        IServiceProvider services,
        Guid cronJobId,
        CancellationToken ct
    )
    {
        var store = services.GetRequiredService<IJobPersistenceProvider>();
        var definition = (await store.GetCronJobByIdAsync(cronJobId, ct))!;
        var now = _Now();
        var workflow = _Assemble(services, definition, now);
        var occurrence = new CronJobOccurrenceEntity
        {
            Id = services.GetRequiredService<IGuidGenerator>().Create(),
            CronJobId = cronJobId,
            CreatedAt = now,
            UpdatedAt = now,
        };

        var result = await store.MaterializeRunNowRecurringWorkflowAsync(
            occurrence,
            workflow,
            definition.ScheduleRevision,
            ct
        );

        return (result.Outcome, workflow.Instance.Id);
    }

    private static Task<CronJobOccurrenceEntity[]> _ReadOccurrencesAsync(
        IJobPersistenceProvider store,
        Guid cronJobId,
        CancellationToken ct
    )
    {
        return store.GetAllCronJobOccurrencesAsync(x => x.CronJobId == cronJobId, ct);
    }

    private static async Task<CronJobOccurrenceEntity[]> _WaitForOccurrencesAsync(
        IJobPersistenceProvider store,
        Guid cronJobId,
        Func<CronJobOccurrenceEntity[], bool> condition,
        CancellationToken ct
    )
    {
        var occurrences = await Eventually.UntilAsync(
            probeCt => _ReadOccurrencesAsync(store, cronJobId, probeCt),
            x => condition(x!),
            timeout: _WaitBudget,
            interval: TimeSpan.FromMilliseconds(100),
            cancellationToken: ct
        );
        condition(occurrences!).Should().BeTrue();

        return occurrences!;
    }

    private static Task _WaitForWorkflowAsync(IJobScheduler scheduler, Guid workflowId, CancellationToken ct)
    {
        return _WaitForStatusAsync(scheduler, workflowId, JobWorkflowStatus.Succeeded, ct);
    }

    private static async Task<JobWorkflowRun> _WaitForStatusAsync(
        IJobScheduler scheduler,
        Guid workflowId,
        JobWorkflowStatus status,
        CancellationToken ct
    )
    {
        var run = await Eventually.UntilAsync(
            probeCt => scheduler.GetWorkflowAsync(workflowId, probeCt),
            r => r is not null && r.Status == status,
            timeout: _WaitBudget,
            interval: TimeSpan.FromMilliseconds(25),
            cancellationToken: ct
        );
        run!.Status.Should().Be(status);

        return run;
    }
}

public sealed record RecurringFirstArgs(string Key);

public sealed record RecurringSecondArgs(string Key);

public sealed record RecurringUndoArgs(string Key);

/// <summary>What holds the second step of one scenario's workflow.</summary>
public sealed class RecurringWorkflowGate
{
    public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>How many more runs of the second step fail before it waits for <see cref="Release"/>.</summary>
    public int FailuresLeft { get; set; }

    public bool FailCompensation { get; set; }

    public bool IgnoreCancellation { get; set; }
}

public sealed class RecurringWorkflowTestModule : IJobsModule
{
    public const string First = "tests.recurring.first";
    public const string Second = "tests.recurring.second";
    public const string Undo = "tests.recurring.undo";

    private static readonly ConcurrentDictionary<string, RecurringWorkflowGate> _Gates = new(StringComparer.Ordinal);

    /// <summary>A second step whose key has no gate runs straight through.</summary>
    public static RecurringWorkflowGate Gate(string key) => _Gates.GetOrAdd(key, static _ => new());

    public static void Register(JobsCatalogBuilder catalog)
    {
        catalog.AddFunctions(
            new Dictionary<string, JobFunctionRegistration>(StringComparer.Ordinal)
            {
                [First] = _Registration(typeof(FirstJob), static (_, _, _) => Task.FromResult(Result.Success)),
                [Second] = _Registration(typeof(SecondJob), static async (_, context, ct) =>
                {
                    var args = (
                        await JobsRequestProvider
                            .GetRequestAsync<RecurringSecondArgs>(context, ct)
                            .ConfigureAwait(false)
                    )!;

                    if (_Gates.TryGetValue(args.Key, out var gate))
                    {
                        if (gate.FailuresLeft > 0)
                        {
                            gate.FailuresLeft--;
                            throw new InvalidOperationException("The second step fails on request.");
                        }

                        gate.Entered.TrySetResult();
                        await gate
                            .Release.Task.WaitAsync(gate.IgnoreCancellation ? CancellationToken.None : ct)
                            .ConfigureAwait(false);
                    }

                    return Result.Success;
                }),
                [Undo] = _Registration(typeof(UndoJob), static async (_, context, ct) =>
                {
                    var args = (
                        await JobsRequestProvider.GetRequestAsync<RecurringUndoArgs>(context, ct).ConfigureAwait(false)
                    )!;

                    if (_Gates.TryGetValue(args.Key, out var gate) && gate.FailCompensation)
                    {
                        throw new InvalidOperationException("The compensation fails on request.");
                    }

                    return Result.Success;
                }),
            }
        );

        catalog.AddDescriptors(
            new Dictionary<string, JobFunctionDescriptor>(StringComparer.Ordinal)
            {
                [First] = new(First, typeof(RecurringFirstArgs), string.Empty, JobPriority.Normal, 0),
                [Second] = new(Second, typeof(RecurringSecondArgs), string.Empty, JobPriority.Normal, 0),
                [Undo] = new(Undo, typeof(RecurringUndoArgs), string.Empty, JobPriority.Normal, 0),
            }
        );
    }

    private static JobFunctionRegistration _Registration(Type jobType, JobFunctionDelegate handler)
    {
        return new JobFunctionRegistration
        {
            CronExpression = string.Empty,
            FailurePolicy = static () => new NoRetryFailurePolicy(),
            Priority = JobPriority.Normal,
            MaxConcurrency = 0,
            JobType = jobType,
            Delegate = handler,
        };
    }

    public sealed class FirstJob : IJob<RecurringFirstArgs>
    {
        public ValueTask<Result> ExecuteAsync(
            JobContext<RecurringFirstArgs> context,
            CancellationToken cancellationToken
        ) => ValueTask.FromResult(Result.Success);
    }

    public sealed class SecondJob : IJob<RecurringSecondArgs>
    {
        public ValueTask<Result> ExecuteAsync(
            JobContext<RecurringSecondArgs> context,
            CancellationToken cancellationToken
        ) => ValueTask.FromResult(Result.Success);
    }

    public sealed class UndoJob : IJob<RecurringUndoArgs>
    {
        public ValueTask<Result> ExecuteAsync(
            JobContext<RecurringUndoArgs> context,
            CancellationToken cancellationToken
        ) => ValueTask.FromResult(Result.Success);
    }
}
