// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Fencing;
using Headless.Hosting;
using Headless.Jobs;
using Headless.Jobs.Provider;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;

namespace Tests.Provider;

/// <summary>
/// The two recovery policies and how each resolves occurrences already sitting in the missed window. The invariant
/// underneath every scenario: recovery must never leave two live occurrences for one instant, and must never execute
/// an instant twice.
/// </summary>
public sealed class CronRecoveryPolicyProviderTests : TestBase
{
    private sealed class FakeTimeJob : TimeJobEntity<FakeTimeJob>;

    private sealed class FakeCronJob : CronJobEntity;

    private const string _Owner = "node-a@incarnation";
    private static readonly DateTimeOffset _Now = new(2026, 7, 26, 17, 30, 0, TimeSpan.Zero);

    // An hourly definition reconciled through 14:00, recovered at 17:30.
    private static readonly DateTime _Watermark = new(2026, 7, 26, 14, 00, 0, DateTimeKind.Utc);
    private static readonly DateTime _EarliestMissed = new(2026, 7, 26, 15, 00, 0, DateTimeKind.Utc);
    private static readonly DateTime _SecondMissed = new(2026, 7, 26, 16, 00, 0, DateTimeKind.Utc);
    private static readonly DateTime _RecoveredThrough = _Now.UtcDateTime;

    [Fact]
    public async Task should_materialize_exactly_one_run_reporting_the_earliest_missed_instant()
    {
        var (provider, definition) = await _SetupAsync();

        var result = await provider.ApplyCronRecoveryAsync(_Request(definition), AbortToken);

        result.Should().NotBeNull();
        result!.CoalescedRun.Should().NotBeNull();
        result.CoalescedRun!.ExecutionTime.Should().Be(_EarliestMissed);
        result.CoalescedRun.RecoveredFromUtc.Should().Be(_EarliestMissed);
        result.CoalescedRun.IsRecoveryRun.Should().BeTrue();
        result.SkippedOccurrenceCount.Should().Be(0);

        var occurrence = (await _OccurrencesAsync(provider, definition.Id)).Should().ContainSingle().Subject;
        occurrence.Id.Should().Be(result.CoalescedRun.Id);
        occurrence.Status.Should().Be(JobStatus.Idle);
        (await provider.GetCronJobByIdAsync(definition.Id, AbortToken))!
            .ReconciledThroughUtc.Should()
            .Be(_RecoveredThrough);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_advance_watermark_without_materializing_under_skip_and_retire_unowned_rows(
        bool hasPreExistingIdle
    )
    {
        var (provider, definition) = await _SetupAsync(MissedRunPolicy.Skip);
        if (hasPreExistingIdle)
        {
            await provider.InsertCronJobOccurrencesAsync(
                [_Occurrence(definition.Id, _EarliestMissed, JobStatus.Idle)],
                AbortToken
            );
        }

        var result = await provider.ApplyCronRecoveryAsync(_Request(definition, MissedRunPolicy.Skip), AbortToken);

        result.Should().NotBeNull();
        result!.CoalescedRun.Should().BeNull();
        result.SkippedOccurrenceCount.Should().Be(hasPreExistingIdle ? 1 : 0);
        var occurrences = await _OccurrencesAsync(provider, definition.Id);
        if (hasPreExistingIdle)
        {
            var stored = occurrences.Should().ContainSingle().Subject;
            stored.Status.Should().Be(JobStatus.Skipped);
            stored.Lease.State.Should().NotBe(RowLeaseState.Active);
        }
        else
        {
            occurrences.Should().BeEmpty();
        }

        var persisted = (await provider.GetCronJobByIdAsync(definition.Id, AbortToken))!;
        persisted.ReconciledThroughUtc.Should().Be(_RecoveredThrough);
        persisted.NextDueUtc.Should().BeAfter(_RecoveredThrough);
    }

    [Fact]
    public async Task should_repurpose_a_queued_occurrence_and_revoke_its_ownership()
    {
        var (provider, definition) = await _SetupAsync();
        var queued = _Occurrence(definition.Id, _EarliestMissed, JobStatus.Queued, owner: "node-b@1");
        await provider.InsertCronJobOccurrencesAsync([queued], AbortToken);

        var result = await provider.ApplyCronRecoveryAsync(_Request(definition), AbortToken);

        result!.CoalescedRun.Should().NotBeNull();
        result.CoalescedRun!.Id.Should().Be(queued.Id);
        var stored = (await _OccurrencesAsync(provider, definition.Id)).Should().ContainSingle().Subject;
        stored.Lease.State.Should().NotBe(RowLeaseState.Active);
        stored.RecoveredFromUtc.Should().Be(_EarliestMissed);
        stored.Status.Should().Be(JobStatus.Idle);
    }

    [Theory]
    [InlineData(JobStatus.InProgress, "node-b@1")]
    [InlineData(JobStatus.Succeeded, null)]
    public async Task should_not_coalesce_or_disturb_an_executing_or_completed_occurrence(
        JobStatus status,
        string? owner
    )
    {
        var (provider, definition) = await _SetupAsync();
        await provider.InsertCronJobOccurrencesAsync(
            [_Occurrence(definition.Id, _EarliestMissed, status, owner)],
            AbortToken
        );

        var result = await provider.ApplyCronRecoveryAsync(_Request(definition), AbortToken);

        result!.CoalescedRun.Should().BeNull();
        var stored = (await _OccurrencesAsync(provider, definition.Id)).Should().ContainSingle().Subject;
        stored.Status.Should().Be(status);
        if (owner is not null)
        {
            stored.Lease.Holder.Should().Be(owner);
        }

        (await provider.GetCronJobByIdAsync(definition.Id, AbortToken))!
            .ReconciledThroughUtc.Should()
            .Be(_RecoveredThrough);
    }

    [Fact]
    public async Task should_leave_no_more_than_one_live_occurrence_per_instant()
    {
        var (provider, definition) = await _SetupAsync();
        await provider.InsertCronJobOccurrencesAsync(
            [
                _Occurrence(definition.Id, _EarliestMissed, JobStatus.Idle),
                _Occurrence(definition.Id, _SecondMissed, JobStatus.Idle),
            ],
            AbortToken
        );

        await provider.ApplyCronRecoveryAsync(_Request(definition), AbortToken);

        var occurrences = await _OccurrencesAsync(provider, definition.Id);
        occurrences.Count(x => x.Status is JobStatus.Idle or JobStatus.Queued or JobStatus.InProgress).Should().Be(1);
        occurrences.Single(x => x.ExecutionTime == _SecondMissed).Status.Should().Be(JobStatus.Skipped);
    }

    [Fact]
    public async Task should_report_null_when_another_node_recovered_the_same_backlog_first()
    {
        var (provider, definition) = await _SetupAsync();

        (await provider.ApplyCronRecoveryAsync(_Request(definition), AbortToken)).Should().NotBeNull();
        (await provider.ApplyCronRecoveryAsync(_Request(definition), AbortToken)).Should().BeNull();
        (await _OccurrencesAsync(provider, definition.Id)).Should().ContainSingle();
    }

    [Fact]
    public async Task should_report_null_and_write_nothing_when_the_revision_moved()
    {
        var (provider, definition) = await _SetupAsync();

        var stale = _Request(definition) with { ExpectedScheduleRevision = definition.ScheduleRevision + 1 };

        (await provider.ApplyCronRecoveryAsync(stale, AbortToken)).Should().BeNull();
        (await provider.GetCronJobByIdAsync(definition.Id, AbortToken))!.ReconciledThroughUtc.Should().Be(_Watermark);
    }

    [Fact]
    public async Task should_report_null_and_write_nothing_when_a_rebase_moved_the_projection()
    {
        var (provider, definition) = await _SetupAsync();
        var request = _Request(definition);
        var rebasedProjection = _EarliestMissed.AddMinutes(30);

        var rebased = await provider.AdvanceCronScheduleAsync(
            new CronScheduleAdvance
            {
                CronJobId = definition.Id,
                ObservedReconciledThroughUtc = definition.ReconciledThroughUtc,
                ObservedNextDueUtc = definition.NextDueUtc,
                ExpectedScheduleRevision = definition.ScheduleRevision,
                ReconciledThroughUtc = definition.ReconciledThroughUtc,
                NextDueUtc = rebasedProjection,
                EvaluationFingerprint = "fingerprint-rebased",
            },
            AbortToken
        );
        rebased.Should().NotBeNull();

        (await provider.ApplyCronRecoveryAsync(request, AbortToken)).Should().BeNull();
        var stored = (await provider.GetCronJobByIdAsync(definition.Id, AbortToken))!;
        stored.ReconciledThroughUtc.Should().Be(_Watermark);
        stored.NextDueUtc.Should().Be(rebasedProjection);
        stored.EvaluationFingerprint.Should().Be("fingerprint-rebased");
        (await _OccurrencesAsync(provider, definition.Id)).Should().BeEmpty();
    }

    [Fact]
    public async Task should_stamp_the_evaluation_fingerprint_when_recovery_commits()
    {
        var (provider, definition) = await _SetupAsync(evaluationFingerprint: "fingerprint-other-node");

        var result = await provider.ApplyCronRecoveryAsync(
            _Request(definition) with
            {
                EvaluationFingerprint = "fingerprint-local",
            },
            AbortToken
        );

        result.Should().NotBeNull();
        (await provider.GetCronJobByIdAsync(definition.Id, AbortToken))!
            .EvaluationFingerprint.Should()
            .Be("fingerprint-local");
    }

    [Fact]
    public async Task should_coalesce_at_the_next_missed_instant_when_the_earliest_is_occupied()
    {
        var (provider, definition) = await _SetupAsync();
        var finished = _Occurrence(definition.Id, _EarliestMissed, JobStatus.Succeeded);
        await provider.InsertCronJobOccurrencesAsync([finished], AbortToken);

        var result = await provider.ApplyCronRecoveryAsync(
            _Request(definition, missedInstants: [_EarliestMissed, _SecondMissed]),
            AbortToken
        );

        result!.CoalescedRun.Should().NotBeNull();
        result.CoalescedRun!.ExecutionTime.Should().Be(_SecondMissed);
        result.CoalescedRun.RecoveredFromUtc.Should().Be(_SecondMissed);
        var occurrences = await _OccurrencesAsync(provider, definition.Id);
        occurrences.Should().HaveCount(2);
        occurrences.Single(x => x.Id == finished.Id).Status.Should().Be(JobStatus.Succeeded);
    }

    [Fact]
    public async Task should_materialize_nothing_when_every_missed_instant_is_occupied()
    {
        var (provider, definition) = await _SetupAsync();
        await provider.InsertCronJobOccurrencesAsync(
            [
                _Occurrence(definition.Id, _EarliestMissed, JobStatus.Succeeded),
                _Occurrence(definition.Id, _SecondMissed, JobStatus.InProgress, _Owner),
            ],
            AbortToken
        );

        var result = await provider.ApplyCronRecoveryAsync(
            _Request(definition, missedInstants: [_EarliestMissed, _SecondMissed]),
            AbortToken
        );

        result!.CoalescedRun.Should().BeNull();
        var occurrences = await _OccurrencesAsync(provider, definition.Id);
        occurrences.Should().HaveCount(2);
        occurrences.Single(x => x.ExecutionTime == _SecondMissed).Status.Should().Be(JobStatus.InProgress);
    }

    [Fact]
    public async Task should_preserve_an_unexamined_idle_n_plus_one_until_the_next_saturated_page()
    {
        var (provider, definition) = await _SetupAsync();
        var nPlusOne = new DateTime(2026, 7, 26, 17, 0, 0, DateTimeKind.Utc);
        var idleNPlusOne = _Occurrence(definition.Id, nPlusOne, JobStatus.Idle);
        await provider.InsertCronJobOccurrencesAsync(
            [
                _Occurrence(definition.Id, _EarliestMissed, JobStatus.Succeeded),
                _Occurrence(definition.Id, _SecondMissed, JobStatus.Succeeded),
                idleNPlusOne,
            ],
            AbortToken
        );

        var first = await provider.ApplyCronRecoveryAsync(
            _Request(definition, missedInstants: [_EarliestMissed, _SecondMissed]) with
            {
                EvaluationSaturated = true,
                BoundedProgressThroughUtc = _SecondMissed,
                NextDueAfterBoundedProgressUtc = nPlusOne,
            },
            AbortToken
        );

        first!.CoalescedRun.Should().BeNull();
        first.ReconciledThroughUtc.Should().Be(_SecondMissed);
        (await _OccurrencesAsync(provider, definition.Id))
            .Single(x => x.Id == idleNPlusOne.Id)
            .Status.Should()
            .Be(JobStatus.Idle);

        var second = await provider.ApplyCronRecoveryAsync(
            _Request(definition, missedInstants: [nPlusOne]) with
            {
                ObservedReconciledThroughUtc = _SecondMissed,
                ObservedNextDueUtc = first.NextDueUtc,
                EarliestMissedUtc = nPlusOne,
            },
            AbortToken
        );

        second!.CoalescedRun.Should().NotBeNull();
        second.CoalescedRun!.Id.Should().Be(idleNPlusOne.Id);
        second.CoalescedRun.RecoveredFromUtc.Should().Be(nPlusOne);
    }

    private static async Task<(
        JobsInMemoryPersistenceProvider<FakeTimeJob, FakeCronJob> Provider,
        FakeCronJob Definition
    )> _SetupAsync(MissedRunPolicy policy = MissedRunPolicy.Coalesce, string? evaluationFingerprint = null)
    {
        var services = new ServiceCollection();
        services.AddHeadlessGuidGenerator();
        services.AddSingleton<TimeProvider>(new FakeTimeProvider(_Now));
        services.AddSingleton(new SchedulerOptionsBuilder { NodeId = _Owner });
        var provider = new JobsInMemoryPersistenceProvider<FakeTimeJob, FakeCronJob>(services.BuildServiceProvider());
        var definition = new FakeCronJob
        {
            Id = Guid.NewGuid(),
            Function = "cron-recovery",
            Expression = "0 0 * * * *",
            ScheduleRevision = 4,
            ReconciledThroughUtc = _Watermark,
            NextDueUtc = _EarliestMissed,
            OnMissedRun = policy,
            MissedRunGraceSeconds = 60,
            EvaluationFingerprint = evaluationFingerprint,
            CreatedAt = _Now.AddDays(-1),
            UpdatedAt = _Now.AddHours(-4),
        };
        await provider.InsertCronJobsAsync([definition], AbortToken);
        return (provider, definition);
    }

    private static Task<CronJobOccurrenceEntity<FakeCronJob>[]> _OccurrencesAsync(
        JobsInMemoryPersistenceProvider<FakeTimeJob, FakeCronJob> provider,
        Guid definitionId
    ) => provider.GetAllCronJobOccurrencesAsync(x => x.CronJobId == definitionId, AbortToken);

    private static CronRecoveryRequest _Request(
        FakeCronJob definition,
        MissedRunPolicy policy = MissedRunPolicy.Coalesce,
        DateTime[]? missedInstants = null
    ) =>
        new()
        {
            CronJobId = definition.Id,
            ObservedReconciledThroughUtc = _Watermark,
            ObservedNextDueUtc = definition.NextDueUtc,
            ExpectedScheduleRevision = definition.ScheduleRevision,
            RecoveredThroughUtc = _RecoveredThrough,
            NextDueUtc = _RecoveredThrough.AddMinutes(30),
            EvaluationFingerprint = "fingerprint-current",
            BoundedProgressThroughUtc = _RecoveredThrough,
            NextDueAfterBoundedProgressUtc = _RecoveredThrough.AddMinutes(30),
            EvaluationSaturated = false,
            Policy = policy,
            EarliestMissedUtc = _EarliestMissed,
            MissedInstantsUtc = missedInstants ?? [_EarliestMissed],
            CoalescedOccurrenceId = Guid.NewGuid(),
            OnNodeDeath = NodeDeathPolicy.Retry,
            OperationTimeUtc = _Now,
        };

    private static CronJobOccurrenceEntity<FakeCronJob> _Occurrence(
        Guid definitionId,
        DateTime executionTime,
        JobStatus status,
        string? owner = null
    ) =>
        new()
        {
            Id = Guid.NewGuid(),
            CronJobId = definitionId,
            Status = status,
            Lease = TestLeases.Held(owner, owner is null ? null : _Now.AddMinutes(5)),
            ExecutionTime = executionTime,
            CreatedAt = _Now.AddHours(-3),
            UpdatedAt = _Now.AddHours(-3),
        };
}
