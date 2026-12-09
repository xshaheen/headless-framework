// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Jobs;
using Headless.Jobs.Internal;
using Headless.Testing.Tests;

namespace Tests;

/// <summary>
/// Cross-provider conformance for the cron overlap policy inside a relational provider's materialization transaction,
/// where the definition row lock makes the unfinished-earlier-occurrence read and the occurrence write one decision.
/// </summary>
public abstract class JobsOverlapConformanceTests<TFixture>(TFixture fixture) : TestBase
    where TFixture : class, IJobsCoordinationFixture
{
    private const string _OverlapReason = "Skipped by overlap policy: an earlier occurrence was still unfinished";

    [Theory]
    [InlineData(
        CronOverlapPolicy.Skip,
        JobStatus.InProgress,
        CronScheduleMaterializationOutcome.OccurrenceSkippedForOverlap
    )]
    [InlineData(CronOverlapPolicy.Skip, JobStatus.Idle, CronScheduleMaterializationOutcome.OccurrenceSkippedForOverlap)]
    [InlineData(CronOverlapPolicy.Skip, JobStatus.Succeeded, CronScheduleMaterializationOutcome.OccurrenceCreated)]
    [InlineData(CronOverlapPolicy.Allow, JobStatus.InProgress, CronScheduleMaterializationOutcome.OccurrenceCreated)]
    public virtual async Task materialization_enforces_overlap_policy_against_earlier_occurrence_state(
        CronOverlapPolicy policy,
        JobStatus earlierStatus,
        CronScheduleMaterializationOutcome expectedOutcome
    )
    {
        var ct = AbortToken;
        await using var host = await fixture.StartHostAsync("overlap-policy", start: false, cancellationToken: ct);
        var cronId = Guid.NewGuid();
        var seeded = await _SeedDueDefinitionAsync(cronId, "overlap-policy", policy, ct);
        await _SeedEarlierAsync(cronId, seeded, earlierStatus, ct);

        var result = await host.Persistence.MaterializeCronScheduleOccurrenceAsync(
            _Materialization(cronId, seeded),
            ct
        );

        result.Outcome.Should().Be(expectedOutcome);
        var materialized = (
            await host.Persistence.GetAllCronJobOccurrencesAsync(x => x.CronJobId == cronId, ct)
        ).Single(x => x.Id == result.OccurrenceId);
        if (expectedOutcome == CronScheduleMaterializationOutcome.OccurrenceSkippedForOverlap)
        {
            materialized.Status.Should().Be(JobStatus.Skipped);
            materialized.SkippedReason.Should().Be(_OverlapReason);
            materialized
                .Disposition.Should()
                .Be(CronOccurrenceDisposition.Accounted, "the skipped instant must never replay");
            (await fixture.ReadCronSchedulePositionAsync(cronId, ct))
                .ReconciledThroughUtc.Should()
                .BeCloseTo(
                    seeded.NextDueUtc,
                    TimeSpan.FromMicroseconds(1),
                    "the schedule moves past a skipped instant"
                );
        }
        else
        {
            materialized.Status.Should().Be(JobStatus.Idle);
        }
    }

    /// <summary>Two racing nodes produce one skipped row and no live one: the loser loses the position fence.</summary>
    [Fact]
    public virtual async Task concurrent_nodes_record_one_skipped_occurrence_and_no_live_one()
    {
        var ct = AbortToken;
        await using var nodeA = await fixture.StartHostAsync("overlap-race-a", start: false, cancellationToken: ct);
        await using var nodeB = await fixture.StartPeerHostAsync("overlap-race-b", start: false, cancellationToken: ct);

        var cronId = Guid.NewGuid();
        var seeded = await _SeedDueDefinitionAsync(cronId, "overlap-race", CronOverlapPolicy.Skip, ct);
        await _SeedEarlierAsync(cronId, seeded, JobStatus.InProgress, ct);

        var results = await Task.WhenAll(
            nodeA.Persistence.MaterializeCronScheduleOccurrenceAsync(_Materialization(cronId, seeded), ct),
            nodeB.Persistence.MaterializeCronScheduleOccurrenceAsync(_Materialization(cronId, seeded), ct)
        );

        results
            .Select(x => x.Outcome)
            .Should()
            .BeEquivalentTo([
                CronScheduleMaterializationOutcome.OccurrenceSkippedForOverlap,
                CronScheduleMaterializationOutcome.LostFence,
            ]);

        var atInstant = (await nodeA.Persistence.GetAllCronJobOccurrencesAsync(x => x.CronJobId == cronId, ct)).Where(
            x => x.ExecutionTime != seeded.ReconciledThroughUtc
        );
        atInstant.Should().ContainSingle().Which.Status.Should().Be(JobStatus.Skipped);
    }

    /// <summary>A recovery run that would overlap an unfinished execution is recorded as skipped, leaving the execution untouched.</summary>
    [Fact]
    public virtual async Task recovery_skips_its_run_while_an_execution_from_before_the_outage_is_unfinished()
    {
        var ct = AbortToken;
        await using var host = await fixture.StartHostAsync("overlap-recovery", start: false, cancellationToken: ct);

        var cronId = Guid.NewGuid();
        await fixture.SeedCronJobAsync(
            cronId,
            "overlap-recovery",
            "0 0 * * * *",
            NodeDeathPolicy.Retry,
            ct,
            reconciledThroughOffsetSeconds: -14400,
            nextDueOffsetSeconds: -10800,
            onOverlap: CronOverlapPolicy.Skip
        );
        var seeded = await fixture.ReadCronSchedulePositionAsync(cronId, ct);
        var runningId = await _SeedEarlierAsync(cronId, seeded, JobStatus.InProgress, ct);

        var result = await host.Persistence.ApplyCronRecoveryAsync(_Recovery(cronId, seeded), ct);

        result.Should().NotBeNull();
        result!.CoalescedRun.Should().BeNull();
        result.OverlapSkippedRun.Should().NotBeNull();

        var occurrences = await host.Persistence.GetAllCronJobOccurrencesAsync(x => x.CronJobId == cronId, ct);
        var skippedRun = occurrences.Single(x => x.Id == result.OverlapSkippedRun!.Id);
        skippedRun.Status.Should().Be(JobStatus.Skipped);
        skippedRun.SkippedReason.Should().Be(_OverlapReason);
        skippedRun.Disposition.Should().Be(CronOccurrenceDisposition.Accounted);
        occurrences.Single(x => x.Id == runningId).Status.Should().Be(JobStatus.InProgress, "never touched");
    }

    /// <summary>The seeded value lands at creation, and a runtime override survives the next startup reconciliation.</summary>
    [Fact]
    public virtual async Task seeding_applies_the_overlap_policy_only_at_creation()
    {
        var ct = AbortToken;
        await using var host = await fixture.StartHostAsync("overlap-seed", start: false, cancellationToken: ct);
        var seed = CronSeedDefinition.ForCronFunction(
            JobsSeedId.DefaultOwner,
            "overlap-seed",
            "0 0 * * * *",
            MissedRunPolicy.Coalesce,
            60,
            CronOverlapPolicy.Skip
        );

        await host.Persistence.MigrateDefinedCronJobsAsync(JobsSeedId.DefaultOwner, [seed], ct);
        var created = (await host.Persistence.GetCronJobsAsync(predicate: null, ct)).Single();
        created.OnOverlap.Should().Be(CronOverlapPolicy.Skip);

        created.OnOverlap = CronOverlapPolicy.Allow;
        var updated = await host.Persistence.UpdateCronJobsAtomicallyAsync(
            [new CronJobAtomicUpdate<CronJobEntity>(created, created.ScheduleRevision, NextOccurrenceFactory: null)],
            DateTimeOffset.UtcNow,
            ct
        );
        updated.Should().NotBeNull();

        await host.Persistence.MigrateDefinedCronJobsAsync(JobsSeedId.DefaultOwner, [seed], ct);

        (await host.Persistence.GetCronJobsAsync(predicate: null, ct))
            .Single()
            .OnOverlap.Should()
            .Be(CronOverlapPolicy.Allow, "the attribute seeds at creation only and never reverts an operator override");
    }

    /// <summary>A schedule edit next to a running occurrence leaves its next instant to materialization.</summary>
    [Fact]
    public virtual async Task schedule_edit_does_not_pre_create_a_replacement_next_to_a_running_occurrence()
    {
        var ct = AbortToken;
        await using var host = await fixture.StartHostAsync("overlap-edit", start: false, cancellationToken: ct);

        var cronId = Guid.NewGuid();
        var seeded = await _SeedDueDefinitionAsync(cronId, "overlap-edit", CronOverlapPolicy.Skip, ct);
        var runningId = await _SeedEarlierAsync(cronId, seeded, JobStatus.InProgress, ct);
        var definition = (await host.Persistence.GetCronJobsAsync(x => x.Id == cronId, ct)).Single();
        definition.Expression = "0 30 * * * *";
        var nextAt = seeded.NextDueUtc.AddHours(1);
        var now = DateTimeOffset.UtcNow;

        var updated = await host.Persistence.UpdateCronJobsAtomicallyAsync(
            [
                new CronJobAtomicUpdate<CronJobEntity>(
                    definition,
                    definition.ScheduleRevision,
                    _ => new CronJobOccurrenceEntity<CronJobEntity>
                    {
                        Id = Guid.NewGuid(),
                        CronJobId = cronId,
                        ExecutionTime = nextAt,
                        Status = JobStatus.Idle,
                        CreatedAt = now,
                        UpdatedAt = now,
                    }
                ),
            ],
            now,
            ct
        );

        updated.Should().NotBeNull();
        (await host.Persistence.GetAllCronJobOccurrencesAsync(x => x.CronJobId == cronId, ct))
            .Should()
            .ContainSingle("no replacement was pre-created")
            .Which.Id.Should()
            .Be(runningId);
        (await fixture.ReadCronSchedulePositionAsync(cronId, ct))
            .NextDueUtc.Should()
            .BeCloseTo(nextAt, TimeSpan.FromMicroseconds(1));
    }

    /// <summary>A live row created ahead of its instant is judged for overlap when the instant falls due.</summary>
    [Fact]
    public virtual async Task materialization_retires_a_pre_created_idle_occurrence_next_to_a_running_one()
    {
        var ct = AbortToken;
        await using var host = await fixture.StartHostAsync("overlap-precreated", start: false, cancellationToken: ct);

        var cronId = Guid.NewGuid();
        var seeded = await _SeedDueDefinitionAsync(cronId, "overlap-precreated", CronOverlapPolicy.Skip, ct);
        await _SeedEarlierAsync(cronId, seeded, JobStatus.InProgress, ct);
        var preCreatedId = Guid.NewGuid();
        await fixture.SeedCronOccurrenceAsync(
            preCreatedId,
            cronId,
            (int)JobStatus.Idle,
            null,
            NodeDeathPolicy.Retry,
            null,
            seeded.NextDueUtc,
            ct
        );

        var result = await host.Persistence.MaterializeCronScheduleOccurrenceAsync(
            _Materialization(cronId, seeded),
            ct
        );

        result.Outcome.Should().Be(CronScheduleMaterializationOutcome.OccurrenceSkippedForOverlap);
        result.OccurrenceId.Should().Be(preCreatedId);
        var retired = (await host.Persistence.GetAllCronJobOccurrencesAsync(x => x.CronJobId == cronId, ct)).Single(x =>
            x.Id == preCreatedId
        );
        retired.Status.Should().Be(JobStatus.Skipped);
        retired.SkippedReason.Should().Be(_OverlapReason);
    }

    private async Task<CronSchedulePosition> _SeedDueDefinitionAsync(
        Guid cronId,
        string function,
        CronOverlapPolicy policy,
        CancellationToken ct
    )
    {
        // Due thirty seconds ago, reconciled through the previous hour: an ordinary on-time tick, not a recovery.
        await fixture.SeedCronJobAsync(
            cronId,
            function,
            "0 0 * * * *",
            NodeDeathPolicy.Retry,
            ct,
            reconciledThroughOffsetSeconds: -3630,
            nextDueOffsetSeconds: -30,
            onOverlap: policy
        );

        return await fixture.ReadCronSchedulePositionAsync(cronId, ct);
    }

    /// <summary>Seeds the previous occurrence at the watermark instant, owned by another node when it is claimed.</summary>
    private async Task<Guid> _SeedEarlierAsync(
        Guid cronId,
        CronSchedulePosition seeded,
        JobStatus status,
        CancellationToken ct
    )
    {
        var id = Guid.NewGuid();
        var owned = status is JobStatus.Queued or JobStatus.InProgress;
        await fixture.SeedCronOccurrenceAsync(
            id,
            cronId,
            (int)status,
            owned ? "node-b@1" : null,
            NodeDeathPolicy.Retry,
            owned ? DateTime.UtcNow.AddMinutes(5) : null,
            seeded.ReconciledThroughUtc,
            ct
        );

        return id;
    }

    private static CronScheduleMaterialization _Materialization(Guid cronId, CronSchedulePosition seeded) =>
        new()
        {
            Advance = new CronScheduleAdvance
            {
                CronJobId = cronId,
                ObservedReconciledThroughUtc = seeded.ReconciledThroughUtc,
                ObservedNextDueUtc = seeded.NextDueUtc,
                ExpectedScheduleRevision = 0L,
                ReconciledThroughUtc = seeded.NextDueUtc,
                NextDueUtc = seeded.NextDueUtc.AddHours(1),
                RequireProjectionDue = true,
            },
            ExecutionTimeUtc = seeded.NextDueUtc,
        };

    private static CronRecoveryRequest _Recovery(Guid cronId, CronSchedulePosition seeded) =>
        new()
        {
            CronJobId = cronId,
            ObservedReconciledThroughUtc = seeded.ReconciledThroughUtc,
            ObservedNextDueUtc = seeded.NextDueUtc,
            ExpectedScheduleRevision = 0L,
            RecoveredThroughUtc = seeded.NextDueUtc.AddHours(2),
            EvaluationFingerprint = "fingerprint-current",
            NextDueUtc = seeded.NextDueUtc.AddHours(3),
            BoundedProgressThroughUtc = seeded.NextDueUtc.AddHours(2),
            NextDueAfterBoundedProgressUtc = seeded.NextDueUtc.AddHours(3),
            EvaluationSaturated = false,
            Policy = MissedRunPolicy.Coalesce,
            EarliestMissedUtc = seeded.NextDueUtc,
            MissedInstantsUtc = [seeded.NextDueUtc],
            CoalescedOccurrenceId = Guid.NewGuid(),
            OnNodeDeath = NodeDeathPolicy.Retry,
            OperationTimeUtc = DateTimeOffset.UtcNow,
        };
}
