// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using Headless;
using Headless.Jobs;
using Headless.Jobs.BackgroundServices;
using Headless.Jobs.Managers;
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

    private static async Task _WaitForWorkflowAsync(IJobScheduler scheduler, Guid workflowId, CancellationToken ct)
    {
        var run = await Eventually.UntilAsync(
            probeCt => scheduler.GetWorkflowAsync(workflowId, probeCt),
            r => r is not null && r.Status != JobWorkflowStatus.Running,
            timeout: _WaitBudget,
            interval: TimeSpan.FromMilliseconds(25),
            cancellationToken: ct
        );
        run!.Status.Should().Be(JobWorkflowStatus.Succeeded);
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
                [First] = _Registration(typeof(FirstJob), static (_, _, _) => Task.CompletedTask),
                [Second] = _Registration(typeof(SecondJob), static async (_, context, ct) =>
                {
                    var args = (
                        await JobsRequestProvider
                            .GetRequestAsync<RecurringSecondArgs>(context, ct)
                            .ConfigureAwait(false)
                    )!;

                    if (_Gates.TryGetValue(args.Key, out var gate))
                    {
                        gate.Entered.TrySetResult();
                        await gate.Release.Task.WaitAsync(ct).ConfigureAwait(false);
                    }
                }),
                [Undo] = _Registration(typeof(UndoJob), static (_, _, _) => Task.CompletedTask),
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
        public ValueTask ExecuteAsync(JobContext<RecurringFirstArgs> context, CancellationToken cancellationToken) =>
            ValueTask.CompletedTask;
    }

    public sealed class SecondJob : IJob<RecurringSecondArgs>
    {
        public ValueTask ExecuteAsync(JobContext<RecurringSecondArgs> context, CancellationToken cancellationToken) =>
            ValueTask.CompletedTask;
    }

    public sealed class UndoJob : IJob<RecurringUndoArgs>
    {
        public ValueTask ExecuteAsync(JobContext<RecurringUndoArgs> context, CancellationToken cancellationToken) =>
            ValueTask.CompletedTask;
    }
}
