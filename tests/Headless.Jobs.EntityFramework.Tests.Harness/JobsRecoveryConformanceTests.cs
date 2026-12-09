// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Fencing;
using Headless.Jobs;
using Headless.Testing.Tests;

namespace Tests;

/// <summary>
/// Cross-provider conformance for misfire recovery. The in-memory suite proves the same scenarios, but it cannot
/// prove them <i>for</i> a relational backend: recovery resolves occurrences and moves the watermark inside one
/// transaction, and whether that composition holds is a property of the store, not of the shared contract.
/// </summary>
/// <remarks>
/// The invariant every scenario shares: recovery never leaves two live occurrences for one instant, and never
/// executes an instant twice.
/// </remarks>
public abstract class JobsRecoveryConformanceTests<TFixture>(TFixture fixture) : TestBase
    where TFixture : class, IJobsCoordinationFixture
{
    private static readonly TimeSpan _Tolerance = TimeSpan.FromMicroseconds(1);

    /// <summary>Coalesce over a multi-occurrence outage produces one run reporting the earliest missed instant.</summary>
    [Fact]
    public virtual Task coalesce_materializes_one_run_stamped_with_the_earliest_missed_instant() =>
        _RunBacklogAsync(
            "recovery-coalesce",
            async (persistence, cronId, seeded, ct) =>
            {
                var result = await persistence.ApplyCronRecoveryAsync(
                    _Request(cronId, seeded, MissedRunPolicy.Coalesce),
                    ct
                );

                result.Should().NotBeNull();
                result!.CoalescedRun.Should().NotBeNull();
                result
                    .CoalescedRun!.ExecutionTime.Should()
                    .BeCloseTo(seeded.NextDueUtc, _Tolerance, "the run reports the earliest missed instant");
                result
                    .CoalescedRun.RecoveredFromUtc.Should()
                    .NotBeNull("the marker must be durable — the watermark has already moved past the backlog");
                result.CoalescedRun.IsRecoveryRun.Should().BeTrue();

                var occurrences = await persistence.GetAllCronJobOccurrencesAsync(x => x.CronJobId == cronId, ct);
                occurrences.Should().ContainSingle("coalesce materializes one run however many were missed");
                occurrences[0].Id.Should().Be(result.CoalescedRun.Id);
                occurrences[0].Status.Should().Be(JobStatus.Idle, "the one preserved recovery run remains claimable");
                result
                    .SkippedOccurrenceCount.Should()
                    .Be(0, "the preserved recovery run is not part of residual cleanup");

                var position = await fixture.ReadCronSchedulePositionAsync(cronId, ct);
                position
                    .ReconciledThroughUtc.Should()
                    .BeCloseTo(_RecoveryInstant(seeded), _Tolerance, "the backlog is never reconsidered");
            }
        );

    [Fact]
    public virtual Task recovery_that_read_before_a_rebase_changes_nothing_after_it() =>
        _RunBacklogAsync(
            "recovery-after-rebase",
            async (persistence, cronId, seeded, ct) =>
            {
                var rebasedProjection = seeded.NextDueUtc.AddMinutes(30);

                var rebased = await persistence.AdvanceCronScheduleAsync(
                    new CronScheduleAdvance
                    {
                        CronJobId = cronId,
                        ObservedReconciledThroughUtc = seeded.ReconciledThroughUtc,
                        ObservedNextDueUtc = seeded.NextDueUtc,
                        ExpectedScheduleRevision = 0L,
                        ReconciledThroughUtc = seeded.ReconciledThroughUtc,
                        NextDueUtc = rebasedProjection,
                        EvaluationFingerprint = "fingerprint-rebased",
                    },
                    ct
                );
                rebased.Should().NotBeNull();

                var result = await persistence.ApplyCronRecoveryAsync(
                    _Request(cronId, seeded, MissedRunPolicy.Coalesce),
                    ct
                );

                result.Should().BeNull("the backlog was evaluated under rules the rebase already replaced");
                (await persistence.GetAllCronJobOccurrencesAsync(x => x.CronJobId == cronId, ct)).Should().BeEmpty();
                var position = await fixture.ReadCronSchedulePositionAsync(cronId, ct);
                position.ReconciledThroughUtc.Should().BeCloseTo(seeded.ReconciledThroughUtc, _Tolerance);
                position.NextDueUtc.Should().BeCloseTo(rebasedProjection, _Tolerance);
                (await persistence.GetCronJobByIdAsync(cronId, ct))!
                    .EvaluationFingerprint.Should()
                    .Be("fingerprint-rebased");
            }
        );

    [Fact]
    public virtual Task committed_recovery_stamps_the_evaluation_fingerprint() =>
        _RunBacklogAsync(
            "recovery-fingerprint",
            async (persistence, cronId, seeded, ct) =>
            {
                var result = await persistence.ApplyCronRecoveryAsync(
                    _Request(cronId, seeded, MissedRunPolicy.Skip) with
                    {
                        EvaluationFingerprint = "fingerprint-local",
                    },
                    ct
                );

                result.Should().NotBeNull();
                (await persistence.GetCronJobByIdAsync(cronId, ct))!
                    .EvaluationFingerprint.Should()
                    .Be("fingerprint-local");
            }
        );

    /// <summary>Skip produces no run and still carries the watermark to the recovery instant.</summary>
    [Fact]
    public virtual Task skip_materializes_nothing_and_still_advances_the_watermark() =>
        _RunBacklogAsync(
            "recovery-skip",
            async (persistence, cronId, seeded, ct) =>
            {
                var result = await persistence.ApplyCronRecoveryAsync(
                    _Request(cronId, seeded, MissedRunPolicy.Skip),
                    ct
                );

                result.Should().NotBeNull();
                result!.CoalescedRun.Should().BeNull();
                (await persistence.GetAllCronJobOccurrencesAsync(x => x.CronJobId == cronId, ct)).Should().BeEmpty();

                var position = await fixture.ReadCronSchedulePositionAsync(cronId, ct);
                position.ReconciledThroughUtc.Should().BeCloseTo(_RecoveryInstant(seeded), _Tolerance);
            }
        );

    /// <summary>AE15: a queued occurrence repurposed by coalesce has its ownership revoked and carries the stamp.</summary>
    [Fact]
    public virtual Task coalesce_repurposes_a_queued_occurrence_and_revokes_ownership() =>
        _RunBacklogAsync(
            "recovery-repurpose",
            async (persistence, cronId, seeded, ct) =>
            {
                // A row already claimed and queued by another node, but not yet executing.
                var occurrenceId = await _SeedOccurrenceAsync(
                    cronId,
                    JobStatus.Queued,
                    seeded.NextDueUtc,
                    ownerId: "node-b@1",
                    activeLease: true,
                    cancellationToken: ct
                );

                var result = await persistence.ApplyCronRecoveryAsync(
                    _Request(cronId, seeded, MissedRunPolicy.Coalesce),
                    ct
                );

                result!.CoalescedRun.Should().NotBeNull();
                result.CoalescedRun!.Id.Should().Be(occurrenceId, "the existing row is reused, not duplicated");

                var stored = (await persistence.GetAllCronJobOccurrencesAsync(x => x.CronJobId == cronId, ct)).Single();
                stored
                    .Lease.State.Should()
                    .NotBe(
                        RowLeaseState.Active,
                        "the prior owner's writes fence on its live lease, so ending that lease is what makes the prior owner "
                            + "drop the row"
                    );
                stored.RecoveredFromUtc.Should().NotBeNull();
                stored.Status.Should().Be(JobStatus.Idle);
            }
        );

    /// <summary>
    /// Over an occupied earliest instant: an executing or terminal row at the earliest missed instant accounts
    /// for that instant only. The rest of the backlog still gets its one run, materialized at the next
    /// unaccounted-for missed instant — not abandoned wholesale.
    /// </summary>
    [Fact]
    public virtual Task coalesce_steps_past_an_occupied_earliest_instant_to_the_next_missed_instant() =>
        _RunBacklogAsync(
            "recovery-step-past",
            async (persistence, cronId, seeded, ct) =>
            {
                var secondMissed = seeded.NextDueUtc.AddHours(1);

                // The earliest missed instant already ran to completion (a resume-created row the fallback picked up).
                var finishedId = await _SeedOccurrenceAsync(
                    cronId,
                    JobStatus.Succeeded,
                    seeded.NextDueUtc,
                    cancellationToken: ct
                );

                var result = await persistence.ApplyCronRecoveryAsync(
                    _Request(cronId, seeded, MissedRunPolicy.Coalesce, [seeded.NextDueUtc, secondMissed]),
                    ct
                );

                result!
                    .CoalescedRun.Should()
                    .NotBeNull("the later tick was genuinely missed even though the earliest ran");
                result.CoalescedRun!.ExecutionTime.Should().BeCloseTo(secondMissed, _Tolerance);
                result.CoalescedRun.RecoveredFromUtc.Should().NotBeNull();
                result
                    .CoalescedRun.RecoveredFromUtc!.Value.Should()
                    .BeCloseTo(secondMissed, _Tolerance, "the run stands for the first unaccounted instant");

                var rows = await persistence.GetAllCronJobOccurrencesAsync(x => x.CronJobId == cronId, ct);
                rows.Should().HaveCount(2);
                rows.Single(x => x.Id == finishedId).Status.Should().Be(JobStatus.Succeeded, "left undisturbed");
            }
        );

    [Fact]
    public virtual Task saturated_coalesce_preserves_an_unexamined_idle_n_plus_one_for_the_next_pass() =>
        _RunBacklogAsync(
            "recovery-saturated-prefix",
            async (persistence, cronId, seeded, ct) =>
            {
                var second = seeded.NextDueUtc.AddHours(1);
                var nPlusOne = seeded.NextDueUtc.AddHours(2);
                _ = await _SeedOccurrenceAsync(cronId, JobStatus.Succeeded, seeded.NextDueUtc, cancellationToken: ct);
                _ = await _SeedOccurrenceAsync(cronId, JobStatus.Succeeded, second, cancellationToken: ct);
                var nPlusOneId = await _SeedOccurrenceAsync(cronId, JobStatus.Idle, nPlusOne, cancellationToken: ct);

                var first = await persistence.ApplyCronRecoveryAsync(
                    _Request(cronId, seeded, MissedRunPolicy.Coalesce, [seeded.NextDueUtc, second]) with
                    {
                        EvaluationSaturated = true,
                        BoundedProgressThroughUtc = second,
                        NextDueAfterBoundedProgressUtc = nPlusOne,
                    },
                    ct
                );

                first!.CoalescedRun.Should().BeNull();
                first.ReconciledThroughUtc.Should().BeCloseTo(second, _Tolerance);
                (await persistence.GetAllCronJobOccurrencesAsync(x => x.CronJobId == cronId, ct))
                    .Single(x => x.Id == nPlusOneId)
                    .Status.Should()
                    .Be(JobStatus.Idle);

                var secondPass = await persistence.ApplyCronRecoveryAsync(
                    _Request(cronId, seeded, MissedRunPolicy.Coalesce, [nPlusOne]) with
                    {
                        ObservedReconciledThroughUtc = second,
                        ObservedNextDueUtc = first.NextDueUtc,
                        EarliestMissedUtc = nPlusOne,
                    },
                    ct
                );

                secondPass!.CoalescedRun.Should().NotBeNull();
                secondPass.CoalescedRun!.Id.Should().Be(nPlusOneId);
            }
        );

    [Fact]
    public virtual async Task fingerprint_keyset_progress_survives_provider_recreation()
    {
        var ct = AbortToken;
        Guid? cursor;
        Guid? highWatermark;
        Guid[] ids =
        [
            new("00000001-0000-0000-0000-000000000000"),
            new("00000002-0000-0000-0000-000000000000"),
            new("00000003-0000-0000-0000-000000000000"),
        ];

        await using (
            var firstHost = await fixture.StartHostAsync("fingerprint-restart-a", start: false, cancellationToken: ct)
        )
        {
            await firstHost.Persistence.InsertCronJobsAsync([.. ids.Select(_StaleDefinition)], ct);
            var first = await _SweepStaleAsync(firstHost.Persistence, limit: 1, cancellationToken: ct);
            first.Candidates.Should().ContainSingle().Which.CronJobId.Should().Be(ids[0]);
            cursor = first.Candidates[0].CronJobId;
            highWatermark = first.SnapshotHighWatermarkId;
            await _DeferStaleAsync(firstHost.Persistence, first.Candidates[0], ct);
        }

        await using var secondHost = await fixture.StartPeerHostAsync(
            "fingerprint-restart-b",
            start: false,
            cancellationToken: ct
        );
        var second = await _SweepStaleAsync(
            secondHost.Persistence,
            limit: 2,
            afterId: cursor,
            throughId: highWatermark,
            allowWrap: true,
            cancellationToken: ct
        );
        second.Candidates.Select(x => x.CronJobId).Should().Equal(ids[1], ids[2]);
    }

    [Fact]
    public virtual async Task fingerprint_wrap_returns_low_id_after_exactly_full_forward_page()
    {
        var ct = AbortToken;
        await using var host = await fixture.StartHostAsync(
            "fingerprint-full-forward-wrap",
            start: false,
            cancellationToken: ct
        );
        var persistence = host.Persistence;
        Guid[] ids =
        [
            new("00000001-0000-0000-0000-000000000000"),
            new("00000003-0000-0000-0000-000000000000"),
            new("00000004-0000-0000-0000-000000000000"),
        ];
        await persistence.InsertCronJobsAsync([.. ids.Select(_StaleDefinition)], ct);

        var first = await _SweepStaleAsync(
            persistence,
            limit: 2,
            afterId: new("00000002-0000-0000-0000-000000000000"),
            throughId: ids[2],
            allowWrap: true,
            cancellationToken: ct
        );

        first.Candidates.Select(x => x.CronJobId).Should().Equal(ids[1], ids[2]);
        first.HasMore.Should().BeTrue();
        first.Wrapped.Should().BeFalse("the page had capacity only to probe the wrapped range");

        foreach (var candidate in first.Candidates)
        {
            await _DeferStaleAsync(persistence, candidate, ct);
        }

        var second = await _SweepStaleAsync(
            persistence,
            limit: 2,
            afterId: first.Candidates[^1].CronJobId,
            throughId: first.SnapshotHighWatermarkId,
            allowWrap: true,
            cancellationToken: ct
        );

        second.Candidates.Should().ContainSingle().Which.CronJobId.Should().Be(ids[0]);
        second.Wrapped.Should().BeTrue();
        second.HasMore.Should().BeFalse();
    }

    /// <summary>An occurrence another node is executing is left alone and its instant is not duplicated.</summary>
    [Fact]
    public virtual Task recovery_leaves_an_executing_occurrence_untouched() =>
        _RunBacklogAsync(
            "recovery-inflight",
            async (persistence, cronId, seeded, ct) =>
            {
                _ = await _SeedOccurrenceAsync(
                    cronId,
                    JobStatus.InProgress,
                    seeded.NextDueUtc,
                    ownerId: "node-b@1",
                    activeLease: true,
                    cancellationToken: ct
                );

                var result = await persistence.ApplyCronRecoveryAsync(
                    _Request(cronId, seeded, MissedRunPolicy.Coalesce),
                    ct
                );

                result!
                    .CoalescedRun.Should()
                    .BeNull("a second run at that instant would duplicate work already in flight");

                var stored = (await persistence.GetAllCronJobOccurrencesAsync(x => x.CronJobId == cronId, ct)).Single();
                stored.Status.Should().Be(JobStatus.InProgress, "running work is never disturbed by recovery");
                JobsCoordinationFixtureExtensions.ActiveHolder(stored.Lease).Should().Be("node-b@1");

                var position = await fixture.ReadCronSchedulePositionAsync(cronId, ct);
                position
                    .ReconciledThroughUtc.Should()
                    .BeCloseTo(_RecoveryInstant(seeded), _Tolerance, "the watermark still advances past it");
            }
        );

    /// <summary>AE10: an occurrence that already completed is not executed a second time.</summary>
    [Fact]
    public virtual Task recovery_does_not_re_execute_a_completed_occurrence() =>
        _RunBacklogAsync(
            "recovery-completed",
            async (persistence, cronId, seeded, ct) =>
            {
                // Terminal, so the filtered uniqueness index no longer covers it — only the recovery-side completed-occurrence check prevents a re-run.
                _ = await _SeedOccurrenceAsync(cronId, JobStatus.Succeeded, seeded.NextDueUtc, cancellationToken: ct);

                var result = await persistence.ApplyCronRecoveryAsync(
                    _Request(cronId, seeded, MissedRunPolicy.Coalesce),
                    ct
                );

                result!.CoalescedRun.Should().BeNull("that instant already ran");
                (await persistence.GetAllCronJobOccurrencesAsync(x => x.CronJobId == cronId, ct))
                    .Should()
                    .ContainSingle()
                    .Which.Status.Should()
                    .Be(JobStatus.Succeeded);
            }
        );

    [Fact]
    public virtual Task direct_claim_preserves_the_recovery_stamp() =>
        _RunBacklogAsync(
            "recovery-direct-claim",
            async (persistence, cronId, seeded, ct) =>
            {
                var recovery = await persistence.ApplyCronRecoveryAsync(
                    _Request(cronId, seeded, MissedRunPolicy.Coalesce),
                    ct
                );
                var coalesced = recovery!.CoalescedRun!;
                var dispatch = new JobManagerDispatchContext(cronId)
                {
                    FunctionName = "recovery-direct-claim",
                    Expression = "0 0 * * * *",
                    NextCronOccurrence = new NextCronOccurrence(coalesced.Id, coalesced.CreatedAt),
                };

                var claimed = await persistence
                    .QueueCronJobOccurrencesAsync((coalesced.ExecutionTime, [dispatch]), ct)
                    .ToArrayAsync(ct);

                var occurrence = claimed.Should().ContainSingle().Which;
                occurrence.Id.Should().Be(coalesced.Id);
                occurrence
                    .RecoveredFromUtc.Should()
                    .BeCloseTo(seeded.NextDueUtc, _Tolerance, "the direct claim projection must carry it");
            },
            start: true
        );

    [Fact]
    public virtual Task fallback_claim_preserves_the_recovery_stamp() =>
        _RunBacklogAsync(
            "recovery-fallback-claim",
            async (persistence, cronId, seeded, ct) =>
            {
                var recovery = await persistence.ApplyCronRecoveryAsync(
                    _Request(cronId, seeded, MissedRunPolicy.Coalesce),
                    ct
                );

                var claimed = await persistence.QueueTimedOutCronJobOccurrencesAsync(ct).ToArrayAsync(ct);

                var occurrence = claimed.Should().ContainSingle().Which;
                occurrence.Id.Should().Be(recovery!.CoalescedRun!.Id);
                occurrence
                    .RecoveredFromUtc.Should()
                    .BeCloseTo(
                        seeded.NextDueUtc,
                        _Tolerance,
                        "the restart/fallback projection must carry the durable stamp"
                    );
            },
            start: true
        );

    [Fact]
    public virtual Task concurrent_recovery_of_one_backlog_produces_exactly_one_winner() =>
        _RunBacklogAsync(
            "recovery-race",
            async (persistence, cronId, seeded, ct) =>
            {
                // Every racer submits the SAME observed watermark, as N nodes waking together on one backlog would. Each needs
                // its own occurrence id: two winners writing the same id would look like one winner and hide the defect.
                var results = await Task.WhenAll(
                    Enumerable
                        .Range(0, 6)
                        .Select(async _ =>
                        {
                            await Task.Yield();
                            return await persistence.ApplyCronRecoveryAsync(
                                _Request(cronId, seeded, MissedRunPolicy.Coalesce),
                                ct
                            );
                        })
                );

                results
                    .Count(x => x is not null)
                    .Should()
                    .Be(1, "the watermark fence must serialize concurrent recoveries down to a single winner");
                (await persistence.GetAllCronJobOccurrencesAsync(x => x.CronJobId == cronId, ct))
                    .Should()
                    .ContainSingle("a losing racer must not materialize a second run for the same backlog");
            }
        );

    private async Task _RunBacklogAsync(
        string nodeId,
        Func<
            IJobPersistenceProvider<TimeJobEntity, CronJobEntity>,
            Guid,
            CronSchedulePosition,
            CancellationToken,
            Task
        > scenario,
        bool start = false
    )
    {
        var ct = AbortToken;
        await using var host = await fixture.StartHostAsync(nodeId, start: start, cancellationToken: ct);
        var cronId = Guid.NewGuid();
        await fixture.SeedCronJobAsync(
            cronId,
            nodeId,
            "0 0 * * * *",
            NodeDeathPolicy.Retry,
            ct,
            reconciledThroughOffsetSeconds: -14400,
            nextDueOffsetSeconds: -10800
        );
        var seeded = await fixture.ReadCronSchedulePositionAsync(cronId, ct);
        await scenario(host.Persistence, cronId, seeded, ct);
    }

    private async Task<Guid> _SeedOccurrenceAsync(
        Guid cronId,
        JobStatus status,
        DateTime executionTime,
        string? ownerId = null,
        bool activeLease = false,
        CancellationToken cancellationToken = default
    )
    {
        var id = Guid.NewGuid();
        await fixture.SeedCronOccurrenceAsync(
            id,
            cronId,
            (int)status,
            ownerId,
            NodeDeathPolicy.Retry,
            activeLease ? DateTime.UtcNow.AddMinutes(5) : null,
            executionTime,
            cancellationToken
        );
        return id;
    }

    private static Task<CronFingerprintSweepPage> _SweepStaleAsync(
        IJobPersistenceProvider<TimeJobEntity, CronJobEntity> persistence,
        int limit,
        Guid? afterId = null,
        Guid? throughId = null,
        bool allowWrap = false,
        CancellationToken cancellationToken = default
    ) =>
        persistence.GetStaleFingerprintDefinitionsAsync(
            new CronFingerprintSweepRequest
            {
                CurrentFingerprints = ["current"],
                Limit = limit,
                AfterId = afterId,
                ThroughId = throughId,
                AllowWrap = allowWrap,
            },
            cancellationToken
        );

    private static async Task _DeferStaleAsync(
        IJobPersistenceProvider<TimeJobEntity, CronJobEntity> persistence,
        CronDispatchCandidate candidate,
        CancellationToken cancellationToken
    ) => (
            await persistence.DeferStaleFingerprintDefinitionAsync(
                new CronFingerprintDeferRequest
                {
                    CronJobId = candidate.CronJobId,
                    ExpectedScheduleRevision = candidate.ScheduleRevision,
                    ObservedReconciledThroughUtc = candidate.ReconciledThroughUtc,
                    ObservedEvaluationFingerprint = candidate.EvaluationFingerprint,
                    InitialDelay = TimeSpan.FromHours(1),
                    MaximumDelay = TimeSpan.FromHours(24),
                },
                cancellationToken
            )
        ).Should().BeTrue();

    private static CronJobEntity _StaleDefinition(Guid id) =>
        new()
        {
            Id = id,
            Function = $"fingerprint-{id:N}",
            Expression = "0 * * * * *",
            ReconciledThroughUtc = DateTime.UnixEpoch,
            NextDueUtc = DateTime.UnixEpoch.AddMinutes(1),
            EvaluationFingerprint = "stale",
            OnMissedRun = MissedRunPolicy.Coalesce,
            MissedRunGraceSeconds = 60,
            Request = [],
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
        };

    private static DateTime _RecoveryInstant(CronSchedulePosition seeded) => seeded.NextDueUtc.AddHours(2);

    private static CronRecoveryRequest _Request(
        Guid cronJobId,
        CronSchedulePosition seeded,
        MissedRunPolicy policy,
        DateTime[]? missedInstants = null
    ) =>
        new()
        {
            CronJobId = cronJobId,
            ObservedReconciledThroughUtc = seeded.ReconciledThroughUtc,
            ObservedNextDueUtc = seeded.NextDueUtc,
            ExpectedScheduleRevision = 0L,
            RecoveredThroughUtc = _RecoveryInstant(seeded),
            NextDueUtc = _RecoveryInstant(seeded).AddHours(1),
            EvaluationFingerprint = "fingerprint-current",
            BoundedProgressThroughUtc = _RecoveryInstant(seeded),
            NextDueAfterBoundedProgressUtc = _RecoveryInstant(seeded).AddHours(1),
            EvaluationSaturated = false,
            Policy = policy,
            EarliestMissedUtc = seeded.NextDueUtc,
            MissedInstantsUtc = missedInstants ?? [seeded.NextDueUtc],
            CoalescedOccurrenceId = Guid.NewGuid(),
            OnNodeDeath = NodeDeathPolicy.Retry,
            OperationTimeUtc = DateTimeOffset.UtcNow,
        };
}
