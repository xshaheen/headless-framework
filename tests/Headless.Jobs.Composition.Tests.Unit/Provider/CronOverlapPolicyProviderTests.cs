// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Hosting;
using Headless.Jobs;
using Headless.Jobs.Internal;
using Headless.Jobs.Provider;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;

namespace Tests.Provider;

/// <summary>
/// The overlap policy as the in-memory provider applies it: at materialization and to a recovery's coalesced run,
/// always against the definition's persisted value.
/// </summary>
public sealed class CronOverlapPolicyProviderTests : TestBase
{
    private sealed class FakeTimeJob : TimeJobEntity<FakeTimeJob>;

    private sealed class FakeCronJob : CronJobEntity;

    private const string _Owner = "node-a@incarnation";
    private static readonly DateTimeOffset _Now = new(2026, 7, 26, 17, 30, 0, TimeSpan.Zero);

    // An hourly definition reconciled through 16:00 whose 17:00 occurrence is due.
    private static readonly DateTime _Previous = new(2026, 7, 26, 16, 00, 0, DateTimeKind.Utc);
    private static readonly DateTime _Due = new(2026, 7, 26, 17, 00, 0, DateTimeKind.Utc);
    private static readonly DateTime _Next = new(2026, 7, 26, 18, 00, 0, DateTimeKind.Utc);

    [Theory]
    [InlineData(JobStatus.Idle)]
    [InlineData(JobStatus.Queued)]
    [InlineData(JobStatus.InProgress)]
    public async Task should_record_the_due_occurrence_as_skipped_while_an_earlier_one_is_unfinished(
        JobStatus unfinished
    )
    {
        var (provider, definition) = await _SetupAsync(CronOverlapPolicy.Skip, previousStatus: unfinished);

        var result = await provider.MaterializeCronScheduleOccurrenceAsync(_Materialization(definition), AbortToken);

        result.Outcome.Should().Be(CronScheduleMaterializationOutcome.OccurrenceSkippedForOverlap);
        var skipped = (await _OccurrencesAsync(provider, definition.Id)).Single(x => x.ExecutionTime == _Due);
        skipped.Id.Should().Be(result.OccurrenceId!.Value);
        skipped.Status.Should().Be(JobStatus.Skipped);
        skipped.SkippedReason.Should().Contain("overlap policy");
        skipped.Disposition.Should().Be(CronOccurrenceDisposition.Accounted);
        var stored = (await provider.GetCronJobByIdAsync(definition.Id, AbortToken))!;
        stored.ReconciledThroughUtc.Should().Be(_Due);
        stored.NextDueUtc.Should().Be(_Next);
    }

    [Theory]
    [InlineData(JobStatus.Succeeded)]
    [InlineData(JobStatus.Failed)]
    [InlineData(JobStatus.Skipped)]
    [InlineData(JobStatus.Cancelled)]
    public async Task should_materialize_normally_when_every_earlier_occurrence_is_finished(JobStatus finished)
    {
        var (provider, definition) = await _SetupAsync(CronOverlapPolicy.Skip, previousStatus: finished);

        var result = await provider.MaterializeCronScheduleOccurrenceAsync(_Materialization(definition), AbortToken);

        result.Outcome.Should().Be(CronScheduleMaterializationOutcome.OccurrenceCreated);
        (await _OccurrencesAsync(provider, definition.Id))
            .Single(x => x.ExecutionTime == _Due)
            .Status.Should()
            .Be(JobStatus.Idle);
    }

    [Fact]
    public async Task should_materialize_alongside_an_unfinished_occurrence_under_allow()
    {
        var (provider, definition) = await _SetupAsync(CronOverlapPolicy.Allow, previousStatus: JobStatus.InProgress);

        var result = await provider.MaterializeCronScheduleOccurrenceAsync(_Materialization(definition), AbortToken);

        result.Outcome.Should().Be(CronScheduleMaterializationOutcome.OccurrenceCreated);
    }

    [Fact]
    public async Task should_ignore_unfinished_occurrences_of_other_definitions()
    {
        var provider = _Create();
        var definition = _Definition(CronOverlapPolicy.Skip);
        var sibling = _Definition(CronOverlapPolicy.Skip);
        await provider.InsertCronJobsAsync([definition, sibling], AbortToken);
        await provider.InsertCronJobOccurrencesAsync(
            [_Occurrence(sibling.Id, _Previous, JobStatus.InProgress)],
            AbortToken
        );

        var result = await provider.MaterializeCronScheduleOccurrenceAsync(_Materialization(definition), AbortToken);

        result.Outcome.Should().Be(CronScheduleMaterializationOutcome.OccurrenceCreated);
    }

    [Fact]
    public async Task should_skip_a_recovery_run_while_an_execution_from_before_the_outage_is_unfinished()
    {
        var (provider, definition) = await _SetupOutageAsync();
        var running = _Occurrence(definition.Id, definition.ReconciledThroughUtc, JobStatus.InProgress);
        await provider.InsertCronJobOccurrencesAsync([running], AbortToken);

        var result = await provider.ApplyCronRecoveryAsync(_Recovery(definition), AbortToken);

        result!.CoalescedRun.Should().BeNull();
        result.OverlapSkippedRun.Should().NotBeNull();
        var occurrences = await _OccurrencesAsync(provider, definition.Id);
        var skippedRun = occurrences.Single(x => x.Id == result.OverlapSkippedRun!.Id);
        skippedRun.Status.Should().Be(JobStatus.Skipped);
        skippedRun.SkippedReason.Should().Contain("overlap policy");
        skippedRun.Disposition.Should().Be(CronOccurrenceDisposition.Accounted);
        occurrences.Single(x => x.Id == running.Id).Status.Should().Be(JobStatus.InProgress);
        (await provider.GetCronJobByIdAsync(definition.Id, AbortToken))!
            .ReconciledThroughUtc.Should()
            .Be(_Now.UtcDateTime);
    }

    [Fact]
    public async Task should_keep_a_recovery_run_when_the_only_blockers_were_retired_by_that_recovery()
    {
        var (provider, definition) = await _SetupOutageAsync();
        await provider.InsertCronJobOccurrencesAsync(
            [
                _Occurrence(definition.Id, _Previous.AddHours(-2), JobStatus.Idle),
                _Occurrence(definition.Id, _Previous.AddHours(-1), JobStatus.Idle),
            ],
            AbortToken
        );

        var result = await provider.ApplyCronRecoveryAsync(
            _Recovery(definition, [_Previous.AddHours(-2), _Previous.AddHours(-1), _Previous]),
            AbortToken
        );

        result!.CoalescedRun.Should().NotBeNull();
        result.OverlapSkippedRun.Should().BeNull();
    }

    [Fact]
    public async Task should_seed_the_resolved_overlap_policy_only_when_a_definition_is_created()
    {
        var provider = _Create();
        var seed = CronSeedDefinition.ForCronFunction(
            JobsSeedId.DefaultOwner,
            "seeded",
            "0 * * * * *",
            MissedRunPolicy.Coalesce,
            60,
            CronOverlapPolicy.Skip
        );

        await provider.MigrateDefinedCronJobsAsync(JobsSeedId.DefaultOwner, [seed], AbortToken);
        var created = (await provider.GetCronJobsAsync(predicate: null, AbortToken)).Single();
        created.OnOverlap.Should().Be(CronOverlapPolicy.Skip);

        var overridden = (FakeCronJob)created.Clone();
        overridden.OnOverlap = CronOverlapPolicy.Allow;
        var updated = await provider.UpdateCronJobsAtomicallyAsync(
            [new CronJobAtomicUpdate<FakeCronJob>(overridden, created.ScheduleRevision, NextOccurrenceFactory: null)],
            _Now,
            AbortToken
        );
        updated!.Single().ScheduleRevision.Should().Be(created.ScheduleRevision);

        await provider.MigrateDefinedCronJobsAsync(JobsSeedId.DefaultOwner, [seed], AbortToken);

        (await provider.GetCronJobsAsync(predicate: null, AbortToken))
            .Single()
            .OnOverlap.Should()
            .Be(CronOverlapPolicy.Allow);
    }

    [Theory]
    [InlineData(CronOverlapPolicy.Skip)]
    [InlineData(CronOverlapPolicy.Allow)]
    public async Task should_gate_edit_replacement_pre_creation_by_overlap_policy_while_running(
        CronOverlapPolicy policy
    )
    {
        var (provider, definition) = await _SetupAsync(policy, previousStatus: JobStatus.InProgress);
        var edited = (FakeCronJob)definition.Clone();
        edited.Expression = "0 30 * * * *";

        var updated = await provider.UpdateCronJobsAtomicallyAsync(
            [new CronJobAtomicUpdate<FakeCronJob>(edited, definition.ScheduleRevision, _NextAt(definition.Id, _Next))],
            _Now,
            AbortToken
        );

        updated.Should().NotBeNull();
        var occurrences = await _OccurrencesAsync(provider, definition.Id);
        if (policy == CronOverlapPolicy.Skip)
        {
            occurrences.Should().ContainSingle("no replacement is pre-created next to a running occurrence");
            (await provider.GetCronJobByIdAsync(definition.Id, AbortToken))!.NextDueUtc.Should().Be(_Next);
        }
        else
        {
            occurrences.Should().Contain(x => x.ExecutionTime == _Next && x.Status == JobStatus.Idle);
        }
    }

    [Fact]
    public async Task should_leave_a_resume_replacement_to_materialization_while_an_occurrence_is_running()
    {
        var (provider, definition) = await _SetupAsync(
            CronOverlapPolicy.Skip,
            previousStatus: JobStatus.InProgress,
            isPaused: true
        );

        var resumed = await provider.ResumeCronJobAsync(
            definition.Id,
            definition.ScheduleRevision,
            _NextAt(definition.Id, _Next),
            _Now,
            AbortToken
        );

        resumed!.NextDueUtc.Should().Be(_Next);
        (await _OccurrencesAsync(provider, definition.Id)).Should().ContainSingle();
    }

    [Fact]
    public async Task should_retire_a_pre_created_idle_occurrence_when_it_falls_due_next_to_a_running_one()
    {
        var (provider, definition) = await _SetupAsync(CronOverlapPolicy.Skip, previousStatus: JobStatus.InProgress);
        var preCreated = _Occurrence(definition.Id, _Due, JobStatus.Idle);
        await provider.InsertCronJobOccurrencesAsync([preCreated], AbortToken);

        var result = await provider.MaterializeCronScheduleOccurrenceAsync(_Materialization(definition), AbortToken);

        result.Outcome.Should().Be(CronScheduleMaterializationOutcome.OccurrenceSkippedForOverlap);
        result.OccurrenceId.Should().Be(preCreated.Id);
        var stored = (await _OccurrencesAsync(provider, definition.Id)).Single(x => x.Id == preCreated.Id);
        stored.Status.Should().Be(JobStatus.Skipped);
        stored.SkippedReason.Should().Contain("overlap policy");
    }

    private static async Task<(
        JobsInMemoryPersistenceProvider<FakeTimeJob, FakeCronJob> Provider,
        FakeCronJob Definition
    )> _SetupAsync(CronOverlapPolicy policy, JobStatus? previousStatus = null, bool isPaused = false)
    {
        var provider = _Create();
        var definition = _Definition(policy);
        definition.IsPaused = isPaused;
        await provider.InsertCronJobsAsync([definition], AbortToken);
        if (previousStatus is { } status)
        {
            await provider.InsertCronJobOccurrencesAsync([_Occurrence(definition.Id, _Previous, status)], AbortToken);
        }

        return (provider, definition);
    }

    private static async Task<(
        JobsInMemoryPersistenceProvider<FakeTimeJob, FakeCronJob> Provider,
        FakeCronJob Definition
    )> _SetupOutageAsync()
    {
        var provider = _Create();
        var definition = _Definition(CronOverlapPolicy.Skip);
        definition.ReconciledThroughUtc = _Previous.AddHours(-3);
        definition.NextDueUtc = _Previous.AddHours(-2);
        await provider.InsertCronJobsAsync([definition], AbortToken);
        return (provider, definition);
    }

    private static Task<CronJobOccurrenceEntity<FakeCronJob>[]> _OccurrencesAsync(
        JobsInMemoryPersistenceProvider<FakeTimeJob, FakeCronJob> provider,
        Guid definitionId
    ) => provider.GetAllCronJobOccurrencesAsync(x => x.CronJobId == definitionId, AbortToken);

    private static Func<DateTime, CronJobOccurrenceEntity<FakeCronJob>?> _NextAt(Guid definitionId, DateTime at) =>
        _ => new CronJobOccurrenceEntity<FakeCronJob>
        {
            Id = Guid.NewGuid(),
            CronJobId = definitionId,
            ExecutionTime = at,
            Status = JobStatus.Idle,
            CreatedAt = _Now,
            UpdatedAt = _Now,
        };

    private static CronScheduleMaterialization _Materialization(FakeCronJob definition) =>
        new()
        {
            Advance = new CronScheduleAdvance
            {
                CronJobId = definition.Id,
                ObservedReconciledThroughUtc = definition.ReconciledThroughUtc,
                ObservedNextDueUtc = definition.NextDueUtc,
                ExpectedScheduleRevision = definition.ScheduleRevision,
                ReconciledThroughUtc = _Due,
                NextDueUtc = _Next,
                RequireProjectionDue = true,
            },
            ExecutionTimeUtc = _Due,
        };

    private static CronRecoveryRequest _Recovery(FakeCronJob definition, DateTime[]? missedInstants = null) =>
        new()
        {
            CronJobId = definition.Id,
            ObservedReconciledThroughUtc = definition.ReconciledThroughUtc,
            ObservedNextDueUtc = definition.NextDueUtc,
            ExpectedScheduleRevision = definition.ScheduleRevision,
            RecoveredThroughUtc = _Now.UtcDateTime,
            EvaluationFingerprint = "fingerprint-current",
            NextDueUtc = _Next,
            BoundedProgressThroughUtc = _Now.UtcDateTime,
            NextDueAfterBoundedProgressUtc = _Next,
            EvaluationSaturated = false,
            Policy = MissedRunPolicy.Coalesce,
            EarliestMissedUtc = definition.NextDueUtc,
            MissedInstantsUtc = missedInstants ?? [definition.NextDueUtc],
            CoalescedOccurrenceId = Guid.NewGuid(),
            OnNodeDeath = NodeDeathPolicy.Retry,
            OperationTimeUtc = _Now,
        };

    private static JobsInMemoryPersistenceProvider<FakeTimeJob, FakeCronJob> _Create()
    {
        var services = new ServiceCollection();
        services.AddHeadlessGuidGenerator();
        services.AddSingleton<TimeProvider>(new FakeTimeProvider(_Now));
        services.AddSingleton(new SchedulerOptionsBuilder { NodeId = _Owner });
        return new JobsInMemoryPersistenceProvider<FakeTimeJob, FakeCronJob>(services.BuildServiceProvider());
    }

    private static FakeCronJob _Definition(CronOverlapPolicy policy) =>
        new()
        {
            Id = Guid.NewGuid(),
            Function = "cron-overlap",
            Expression = "0 0 * * * *",
            ScheduleRevision = 2,
            ReconciledThroughUtc = _Previous,
            NextDueUtc = _Due,
            OnMissedRun = MissedRunPolicy.Coalesce,
            MissedRunGraceSeconds = 3600,
            OnOverlap = policy,
            CreatedAt = _Now.AddDays(-1),
            UpdatedAt = _Now.AddHours(-4),
        };

    private static CronJobOccurrenceEntity<FakeCronJob> _Occurrence(
        Guid definitionId,
        DateTime executionTime,
        JobStatus status
    ) =>
        new()
        {
            Id = Guid.NewGuid(),
            CronJobId = definitionId,
            ExecutionTime = executionTime,
            Status = status,
            Lease = TestLeases.Held(
                status is JobStatus.Queued or JobStatus.InProgress ? "node-b@1" : null,
                status is JobStatus.Queued or JobStatus.InProgress ? _Now.AddMinutes(5) : null
            ),
            CreatedAt = _Now.AddHours(-2),
            UpdatedAt = _Now.AddHours(-2),
        };
}
