// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using Headless.Hosting;
using Headless.Jobs;
using Headless.Primitives;
using Headless.Reliability;
using Headless.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

/// <summary>
/// Cross-store conformance suite for schedule policies. Blackouts are whole excluded dates around today, so every
/// admitted instant is known without waiting for a window.
/// </summary>
public static class JobsSchedulePolicyScenarios
{
    public const string SeededPolicy = "tests-seeded-calendar";

    private static readonly TimeSpan _WaitBudget = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan _Precision = TimeSpan.FromMilliseconds(1);

    // wall-clock: the stores judge admission by their real clock, so blackouts have to surround the real today.
    private static DateTimeOffset _Now() => DateTimeOffset.UtcNow;

    // Each scenario reads the date once, so a run that crosses midnight still agrees with what it excluded.
    private static DateOnly _Today() => DateOnly.FromDateTime(_Now().UtcDateTime);

    /// <summary>Registers what the scenarios expect of the host.</summary>
    public static void Configure(JobsOptionsBuilder jobs)
    {
        jobs.AddModule<SchedulePolicyTestModule>();
        jobs.SeedSchedulePolicy(SeededPolicy, static policy => policy.ExcludeAnnualDate(1, 1));
        jobs.ConfigureScheduler(static scheduler => scheduler.FallbackIntervalChecker = TimeSpan.FromMilliseconds(100));
    }

    public static async Task PolicyLifecycleScenarioAsync(IServiceProvider services, CancellationToken ct)
    {
        var today = _Today();
        var scheduler = services.GetRequiredService<IJobScheduler>();
        var inspector = services.GetRequiredService<IJobInspector>();
        var suffix = Guid.NewGuid().ToString("N");
        var holidays = _Closed($"holidays-{suffix}", today, days: 1);
        var office = new SchedulePolicyBuilder($"office-{suffix}").ExceptWhen($"closed-{suffix}").Build();

        // Seeding is a deploy step, so the scenario runs it the way the seed verb does.
        await services
            .GetServices<ISeeder>()
            .Single(x => string.Equals(x.Name, "Jobs", StringComparison.Ordinal))
            .SeedAsync(ct);
        (await inspector.GetSchedulePolicyAsync(SeededPolicy, ct))!.SeedOwner.Should().NotBeNull();

        var created = await scheduler.UpsertSchedulePolicyAsync(holidays, ct);
        created.Version.Should().Be(1);
        created.SeedOwner.Should().BeNull();
        created.ExcludedDates.Should().Equal(holidays.ExcludedDates);

        // An unchanged write is not a new revision, and a changed one is.
        (await scheduler.UpsertSchedulePolicyAsync(holidays, ct)).Version.Should().Be(1);
        var widened = _Closed(holidays.Name, today, days: 2);
        (await scheduler.UpsertSchedulePolicyAsync(widened, ct)).Version.Should().Be(2);

        await scheduler.UpsertSchedulePolicyAsync(_Closed($"closed-{suffix}", today, days: 1), ct);
        (await scheduler.UpsertSchedulePolicyAsync(office, ct)).Version.Should().Be(1);
        await scheduler.UpsertSchedulePolicyAsync(_Closed($"closed-{suffix}", today, days: 2), ct);
        (await inspector.GetSchedulePolicyAsync(office.Name, ct))!.Version.Should().Be(2);

        var names = (await inspector.ListSchedulePoliciesAsync(ct)).Select(x => x.Name).ToList();
        names.Should().Contain([holidays.Name, office.Name, $"closed-{suffix}"]);
        names.Should().BeInAscendingOrder(StringComparer.Ordinal);

        var missing = () =>
            scheduler.UpsertSchedulePolicyAsync(
                new SchedulePolicyBuilder($"orphan-{suffix}").Require($"nowhere-{suffix}").Build(),
                ct
            );
        await missing.Should().ThrowAsync<JobSchedulePolicyNotFoundException>();

        var cycle = () =>
            scheduler.UpsertSchedulePolicyAsync(
                new SchedulePolicyBuilder($"closed-{suffix}").Require(office.Name).Build(),
                ct
            );
        await cycle.Should().ThrowAsync<ArgumentException>();

        var inUse = () => scheduler.DeleteSchedulePolicyAsync($"closed-{suffix}", ct);
        (await inUse.Should().ThrowAsync<JobSchedulePolicyInUseException>())
            .Which.ReferencingPolicyNames.Should()
            .Equal(office.Name);

        (await scheduler.DeleteSchedulePolicyAsync(office.Name, ct)).Should().BeTrue();
        (await scheduler.DeleteSchedulePolicyAsync($"closed-{suffix}", ct)).Should().BeTrue();
        (await scheduler.DeleteSchedulePolicyAsync($"closed-{suffix}", ct)).Should().BeFalse();
        (await inspector.GetSchedulePolicyAsync(office.Name, ct)).Should().BeNull();
    }

    public static async Task TimeJobAdmissionScenarioAsync(IServiceProvider services, CancellationToken ct)
    {
        var today = _Today();
        var scheduler = services.GetRequiredService<IJobScheduler>();
        var manager = services.GetRequiredService<ITimeJobManager>();
        var store = services.GetRequiredService<IJobPersistenceProvider>();
        var suffix = Guid.NewGuid().ToString("N");
        var closed = _Closed($"closed-{suffix}", today, days: 3);
        await scheduler.UpsertSchedulePolicyAsync(closed, ct);
        var opening = _Opening(today, days: 3);
        var asked = _Now().AddHours(1);

        // Reject, the default, throws and writes nothing.
        {
            var rejected = () =>
                scheduler.ScheduleAsync(
                    new PolicyArgs(suffix),
                    asked,
                    new JobOptions { SchedulePolicyName = closed.Name },
                    ct
                );
            var thrown = await rejected.Should().ThrowAsync<JobSchedulePolicyRejectedException>();
            thrown.Which.PolicyName.Should().Be(closed.Name);
        }

        // MoveForward stores the reopening and keeps what was asked for.
        Guid movedId;
        {
            movedId = await scheduler.ScheduleAsync(
                new PolicyArgs(suffix),
                asked,
                new JobOptions
                {
                    SchedulePolicyName = closed.Name,
                    SchedulePolicyViolationAction = SchedulePolicyViolationAction.MoveForward,
                },
                ct
            );

            var job = (await JobsScenarioReads.ReadAsync(store, movedId, ct))!;
            job.Status.Should().Be(JobStatus.Idle);
            job.SchedulePolicyName.Should().Be(closed.Name);
            job.ScheduledAt.Should().BeCloseTo(opening, _Precision);
            job.RequestedScheduledAt.Should().BeCloseTo(asked, _Precision);
        }

        // Skip records the run that will never happen.
        {
            var skippedId = await scheduler.ScheduleAsync(
                new PolicyArgs(suffix),
                asked,
                new JobOptions
                {
                    SchedulePolicyName = closed.Name,
                    SchedulePolicyViolationAction = SchedulePolicyViolationAction.Skip,
                },
                ct
            );

            var job = (await JobsScenarioReads.ReadAsync(store, skippedId, ct))!;
            job.Status.Should().Be(JobStatus.Skipped);
            job.SkippedReason.Should().Contain(closed.Name);
            job.ScheduledAt.Should().BeCloseTo(asked, _Precision);
        }

        // An edit is judged only when it moves the job.
        {
            var job = (await JobsScenarioReads.ReadAsync(store, movedId, ct))!;
            job.Description = "edited";
            (await manager.UpdateAsync(job, ct)).IsSucceeded.Should().BeTrue();

            job = (await JobsScenarioReads.ReadAsync(store, movedId, ct))!;
            job.ScheduledAt = asked;
            var moved = await manager.UpdateAsync(job, ct);
            moved.IsSucceeded.Should().BeFalse();
            moved.Exception.Should().BeOfType<JobSchedulePolicyRejectedException>();
        }

        // Attaching or switching a policy is judged even when the instant stays.
        {
            var plainId = await scheduler.ScheduleAsync(new PolicyArgs(suffix), asked, ct);

            foreach (
                var (policyName, refusal) in new[]
                {
                    (closed.Name, typeof(JobSchedulePolicyRejectedException)),
                    ($"nowhere-{suffix}", typeof(JobSchedulePolicyNotFoundException)),
                }
            )
            {
                var job = (await JobsScenarioReads.ReadAsync(store, plainId, ct))!;
                job.SchedulePolicyName = policyName;
                var attached = await manager.UpdateAsync(job, ct);
                attached.IsSucceeded.Should().BeFalse();
                attached.Exception.Should().BeOfType(refusal);
            }

            (await manager.DeleteAsync(plainId, ct)).IsSucceeded.Should().BeTrue();
        }

        // An immediate run stores the instant that was judged, not a later read of the store clock.
        {
            var always = new SchedulePolicyBuilder($"always-{suffix}").Build();
            await scheduler.UpsertSchedulePolicyAsync(always, ct);
            var jobId = await scheduler.EnqueueAsync(
                new PolicyArgs($"immediate-{suffix}"),
                new JobOptions { SchedulePolicyName = always.Name },
                ct
            );

            var job = (await JobsScenarioReads.ReadAsync(store, jobId, ct))!;
            job.RequestedScheduledAt.Should().NotBeNull();
            job.ScheduledAt.Should().Be(job.RequestedScheduledAt);
        }

        // An admitted instant is stored as asked and the job runs.
        {
            var open = new SchedulePolicyBuilder($"open-{suffix}").Build();
            await scheduler.UpsertSchedulePolicyAsync(open, ct);
            var correlation = Guid.NewGuid().ToString("N");
            var jobId = await scheduler.ScheduleAsync(
                new PolicyArgs(correlation),
                _Now(),
                new JobOptions { SchedulePolicyName = open.Name },
                ct
            );

            await Eventually.UntilAsync(
                probeCt => JobsScenarioReads.ReadAsync(store, jobId, probeCt),
                j => j?.Status is JobStatus.Succeeded or JobStatus.DueDone,
                timeout: _WaitBudget,
                interval: TimeSpan.FromMilliseconds(25),
                cancellationToken: ct
            );
            SchedulePolicyTestModule.Invocations(correlation).Should().Be(1);
        }

        // Requeue is an operator action, so a calendar that closed after the run failed does not stop it.
        {
            var name = $"requeue-{suffix}";
            await scheduler.UpsertSchedulePolicyAsync(new SchedulePolicyBuilder(name).Build(), ct);
            var correlation = $"{SchedulePolicyTestModule.FailingPrefix}{suffix}";
            var jobId = await scheduler.ScheduleAsync(
                new PolicyArgs(correlation),
                _Now(),
                new JobOptions { SchedulePolicyName = name },
                ct
            );
            await Eventually.UntilAsync(
                probeCt => JobsScenarioReads.ReadAsync(store, jobId, probeCt),
                j => j?.Status is JobStatus.Failed,
                timeout: _WaitBudget,
                interval: TimeSpan.FromMilliseconds(25),
                cancellationToken: ct
            );
            await scheduler.UpsertSchedulePolicyAsync(_Closed(name, today, days: 3), ct);

            (await scheduler.RequeueAsync(jobId, ct)).Should().Be(JobRequeueOutcome.Requeued);

            await Eventually.UntilAsync(
                _ => Task.FromResult(SchedulePolicyTestModule.Invocations(correlation)),
                count => count == 2,
                timeout: _WaitBudget,
                interval: TimeSpan.FromMilliseconds(25),
                cancellationToken: ct
            );
        }

        SchedulePolicyTestModule.Invocations(suffix).Should().Be(0);

        var unknown = () =>
            scheduler.ScheduleAsync(
                new PolicyArgs(suffix),
                asked,
                new JobOptions { SchedulePolicyName = $"nowhere-{suffix}" },
                ct
            );
        await unknown.Should().ThrowAsync<JobSchedulePolicyNotFoundException>();
    }

    public static async Task IdempotentReplayScenarioAsync(IServiceProvider services, CancellationToken ct)
    {
        var today = _Today();
        var scheduler = services.GetRequiredService<IJobScheduler>();
        var suffix = Guid.NewGuid().ToString("N");
        var asked = _Now().AddHours(1);
        var shifts = $"shifts-{suffix}";
        await scheduler.UpsertSchedulePolicyAsync(new SchedulePolicyBuilder(shifts).Build(), ct);
        var keyed = new JobOptions
        {
            SchedulePolicyName = shifts,
            IdempotencyKey = $"accepted-{suffix}",
            IdempotencyTtl = TimeSpan.FromHours(1),
        };
        var acceptedId = await scheduler.ScheduleAsync(new PolicyArgs(suffix), asked, keyed, ct);
        await scheduler.UpsertSchedulePolicyAsync(_Closed(shifts, today, days: 3), ct);

        (await scheduler.ScheduleAsync(new PolicyArgs(suffix), asked, keyed, ct)).Should().Be(acceptedId);

        var fresh = keyed with { IdempotencyKey = $"refused-{suffix}" };
        var refused = () => scheduler.ScheduleAsync(new PolicyArgs(suffix), asked, fresh, ct);
        await refused.Should().ThrowAsync<JobSchedulePolicyRejectedException>();

        // The refusal reserved nothing, so the same key still creates a job.
        var later = await scheduler.ScheduleAsync(new PolicyArgs(suffix), _Opening(today, days: 3), fresh, ct);
        later.Should().NotBe(acceptedId);

        await scheduler.DeleteSchedulePolicyAsync(shifts, ct);
        (await scheduler.ScheduleAsync(new PolicyArgs(suffix), asked, keyed, ct)).Should().Be(acceptedId);
    }

    public static async Task WorkflowAdmissionScenarioAsync(IServiceProvider services, CancellationToken ct)
    {
        var today = _Today();
        var scheduler = services.GetRequiredService<IJobScheduler>();
        var suffix = Guid.NewGuid().ToString("N");
        var closed = _Closed($"closed-{suffix}", today, days: 3);
        await scheduler.UpsertSchedulePolicyAsync(closed, ct);
        var builder = JobWorkflow
            .Start(new PolicyArgs(suffix), _Now().AddHours(1))
            .SchedulePolicy(closed.Name, SchedulePolicyViolationAction.Skip);
        builder.Root.Then(new PolicyArgs(suffix));

        var workflowId = await scheduler.EnqueueAsync(builder.Build(), ct);

        var run = await Eventually.UntilAsync(
            probeCt => scheduler.GetWorkflowAsync(workflowId, probeCt),
            r => r is not null && r.Status != JobWorkflowStatus.Running,
            timeout: _WaitBudget,
            interval: TimeSpan.FromMilliseconds(25),
            cancellationToken: ct
        );
        run!.Status.Should().Be(JobWorkflowStatus.Skipped);
        run.EndReason.Should().Be(JobWorkflowEndReason.SchedulePolicy);
        run.StepCounts.GetValueOrDefault(JobStatus.Skipped).Should().Be(2);
        SchedulePolicyTestModule.Invocations(suffix).Should().Be(0);
    }

    public static async Task CronProjectionScenarioAsync(IServiceProvider services, CancellationToken ct)
    {
        var today = _Today();
        var scheduler = services.GetRequiredService<IJobScheduler>();
        var store = services.GetRequiredService<IJobPersistenceProvider>();
        var suffix = Guid.NewGuid().ToString("N");
        var name = $"cron-{suffix}";
        await scheduler.UpsertSchedulePolicyAsync(_Closed(name, today, days: 2), ct);

        var cronJobId = await scheduler.ScheduleRecurringAsync(
            new PolicyArgs(suffix),
            "0 0 * * * *",
            new RecurringJobOptions { SchedulePolicyName = name },
            ct
        );

        var cronJob = (await store.GetCronJobByIdAsync(cronJobId, ct))!;
        cronJob.SchedulePolicyName.Should().Be(name);

        // The dispatcher positions a new definition on its own pass.
        cronJob = await _WaitForPositionAsync(store, cronJobId, _Opening(today, days: 2), ct);
        cronJob.NextDueAt.Should().Be(_Opening(today, days: 2));

        // Resume stores the policy version it projected under, whatever the paused row carried.
        (await scheduler.PauseCronAsync(cronJobId, ct)).Should().BeTrue();
        var stale = (await store.GetCronJobByIdAsync(cronJobId, ct))!;
        stale.SchedulePolicyVersion = 0;
        await store.UpdateCronJobsAsync([stale], ct);
        (await scheduler.ResumeCronAsync(cronJobId, ct)).Should().BeTrue();
        (await store.GetCronJobByIdAsync(cronJobId, ct))!.SchedulePolicyVersion.Should().Be(1);

        // Resume materialized a run ahead of its instant, which the tighter calendar now excludes.
        var pending = (await store.GetAllCronJobOccurrencesAsync(x => x.CronJobId == cronJobId, ct)).Single(x =>
            x.ScheduledAt == _Opening(today, days: 2) && x.Status is JobStatus.Idle or JobStatus.Queued
        );
        await scheduler.UpsertSchedulePolicyAsync(_Closed(name, today, days: 4), ct);

        var retired = (await store.GetAllCronJobOccurrencesAsync(x => x.CronJobId == cronJobId, ct)).Single(x =>
            x.Id == pending.Id
        );
        retired.Status.Should().Be(JobStatus.Skipped);
        retired.Disposition.Should().Be(CronOccurrenceDisposition.ReplacementOwed);

        cronJob = (await store.GetCronJobByIdAsync(cronJobId, ct))!;
        cronJob.NextDueAt.Should().Be(_Opening(today, days: 4));
        cronJob.SchedulePolicyVersion.Should().Be(2);

        var inUse = () => scheduler.DeleteSchedulePolicyAsync(name, ct);
        (await inUse.Should().ThrowAsync<JobSchedulePolicyInUseException>()).Which.CronJobCount.Should().Be(1);
        SchedulePolicyTestModule.Invocations(suffix).Should().Be(0);

        var owner = $"policy-owner-{suffix}";
        var declared = new CronSeedDefinition(
            Id: Guid.NewGuid(),
            Marker: $"headless.jobs.seed:{owner}:decl:yearly",
            Function: SchedulePolicyTestModule.Function,
            Expression: "0 0 0 1 1 *",
            OnMissedRun: MissedRunPolicy.Skip,
            MissedRunGraceSeconds: 0,
            OnOverlap: CronOverlapPolicy.Allow,
            EvaluationFingerprint: "fp",
            ContractVersion: JobContract.InitialVersion
        );

        foreach (var policyName in new[] { null, name, null })
        {
            await store.MigrateDefinedCronJobsAsync(owner, [declared with { SchedulePolicyName = policyName }], ct);
            (await store.GetCronJobByIdAsync(declared.Id, ct))!.SchedulePolicyName.Should().Be(policyName);
        }

        await store.MigrateDefinedCronJobsAsync(owner, [], ct);
    }

    private static Task<CronJobEntity> _WaitForPositionAsync(
        IJobPersistenceProvider store,
        Guid cronJobId,
        DateTimeOffset expected,
        CancellationToken ct
    )
    {
        return Eventually.UntilAsync(
            async probeCt => (await store.GetCronJobByIdAsync(cronJobId, probeCt))!,
            job => job.NextDueAt == expected,
            timeout: _WaitBudget,
            interval: TimeSpan.FromMilliseconds(25),
            cancellationToken: ct
        );
    }

    // Excludes today and the following days - 1, in UTC.
    private static SchedulePolicy _Closed(string name, DateOnly today, int days)
    {
        var builder = new SchedulePolicyBuilder(name);

        // Yesterday too, so a run that crosses midnight still finds today excluded.
        for (var day = -1; day < days; day++)
        {
            builder.ExcludeDate(today.AddDays(day));
        }

        return builder.Build();
    }

    private static DateTimeOffset _Opening(DateOnly today, int days)
    {
        return new DateTimeOffset(today.AddDays(days).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
    }
}

public sealed record PolicyArgs(string Correlation);

public sealed class SchedulePolicyTestModule : IJobsModule
{
    public const string Function = "tests.schedule-policy.standard";

    private static readonly ConcurrentDictionary<string, int> _Invocations = new(StringComparer.Ordinal);

    /// <summary>A correlation that starts with this makes every run fail.</summary>
    public const string FailingPrefix = "fail-";

    public static int Invocations(string correlation) => _Invocations.GetValueOrDefault(correlation);

    public static void Register(JobsCatalogBuilder catalog)
    {
        catalog.AddFunctions(
            new Dictionary<string, JobFunctionRegistration>(StringComparer.Ordinal)
            {
                [Function] = new()
                {
                    CronExpression = string.Empty,
                    FailurePolicy = static () => new NoRetryFailurePolicy(),
                    Priority = JobPriority.Normal,
                    MaxConcurrency = 0,
                    JobType = typeof(PolicyJob),
                    Delegate = static async (_, ctx, ct) =>
                    {
                        var args = (
                            await JobsRequestProvider.GetRequestAsync<PolicyArgs>(ctx, ct).ConfigureAwait(false)
                        )!;
                        _Invocations.AddOrUpdate(args.Correlation, 1, static (_, count) => count + 1);

                        if (args.Correlation.StartsWith(FailingPrefix, StringComparison.Ordinal))
                        {
                            throw new InvalidOperationException("This run is asked to fail.");
                        }

                        return Result.Success;
                    },
                },
            }
        );

        catalog.AddDescriptors(
            new Dictionary<string, JobFunctionDescriptor>(StringComparer.Ordinal)
            {
                [Function] = new(Function, typeof(PolicyArgs), string.Empty, JobPriority.Normal, 0),
            }
        );
    }

    public sealed class PolicyJob : IJob<PolicyArgs>
    {
        public ValueTask<Result> ExecuteAsync(JobContext<PolicyArgs> context, CancellationToken cancellationToken) =>
            ValueTask.FromResult(Result.Success);
    }
}
