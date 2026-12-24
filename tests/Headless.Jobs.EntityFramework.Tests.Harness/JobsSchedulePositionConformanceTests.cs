// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;
using Headless.Jobs;
using Headless.Jobs.Internal;
using Headless.Testing.Tests;
using Headless.UnitOfWork;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

/// <summary>
/// Provider-neutral conformance for the cron schedule-position advance — the compare-and-advance through which a
/// definition's watermark and dispatch projection move. Every scenario here must hold identically on each relational
/// backend, because the scheduler's correctness rests on exactly one property: concurrent nodes advancing from the
/// same observed watermark produce exactly one winner, and a node holding a stale definition cannot advance at all.
/// </summary>
/// <remarks>
/// These are outcome tests. The complementary guard on the SQL itself lives in
/// <see cref="JobsDatabaseClockConformanceTests{TFixture}.schedule_advance_sql_is_owned_by_the_database_clock"/>,
/// and it is the decisive one for clock ownership: a regression to a client-evaluated clock ignores
/// <c>TimeProvider</c> altogether and would slip past the injected skew exercised below. The skew test proves the
/// observable outcome; the SQL capture proves the mechanism. Neither alone is sufficient.
/// <para>
/// No <c>StartAsync</c> for the advance and materialize scenarios: those are direct persistence calls that take no
/// ownership and stamp no lease, so they must not depend on membership or on a skewed clock driving them. The
/// rationale does NOT extend to the claim path — it does take ownership, and a claim scenario run against an
/// unstarted host returns empty at its membership gate before reaching anything the test means to exercise. Claim
/// scenarios here start the host.
/// </para>
/// </remarks>
public abstract class JobsSchedulePositionConformanceTests<TFixture>(TFixture fixture) : TestBase
    where TFixture : class, IJobsCoordinationFixture
{
    private static readonly TimeSpan _Tolerance = TimeSpan.FromMicroseconds(1);
    private static readonly TimeProvider _FarBehindClock = new SkewedTimeProvider(TimeSpan.FromDays(-4000));

    [Fact]
    public virtual Task advance_from_the_observed_watermark_persists_the_new_position() =>
        _RunWithCronAsync("advance-happy", async (persistence, cronId, seeded, ct) =>
        {
            var newProjection = seeded.NextDueUtc.AddMinutes(1);

            var result = await persistence.AdvanceCronScheduleAsync(_Advance(cronId, seeded), ct);

            result.Should().NotBeNull();
            var advanced = result!;

            // Bounded rather than exact: PostgreSQL materializes at microsecond granularity while SQL Server datetime2(7)
            // keeps ticks, so a round-tripped instant is only ever equal to within the column's precision.
            _AssertPositionCloseTo(advanced, seeded.NextDueUtc, newProjection);
            _AssertPositionCloseTo(
                await fixture.ReadCronSchedulePositionAsync(cronId, ct),
                seeded.NextDueUtc,
                newProjection
            );

            // The returned instant is the store's, so it must sit near real time — this is what recovery later compares
            // the watermark against.
            advanced.StoreUtcNow.Should().BeCloseTo(DateTime.UtcNow, TimeSpan.FromMinutes(1));
        });

    [Fact]
    public virtual Task advance_with_a_stale_watermark_changes_nothing() =>
        _RunWithCronAsync("advance-stale-watermark", async (persistence, cronId, seeded, ct) =>
        {
            // A watermark the definition never held: this is the losing racer's view after someone else advanced.
            var result = await persistence.AdvanceCronScheduleAsync(
                _Advance(cronId, seeded) with
                {
                    ObservedReconciledThroughUtc = seeded.ReconciledThroughUtc.AddSeconds(-30),
                },
                ct
            );

            result.Should().BeNull("losing the watermark fence is reported by a null result, never by an exception");
            await _AssertPositionUnchangedAsync(cronId, seeded, ct);
        });

    [Fact]
    public virtual Task advance_with_a_stale_projection_changes_nothing() =>
        _RunWithCronAsync("advance-stale-projection", async (persistence, cronId, seeded, ct) =>
        {
            // Watermark and revision match; only the projection is one the row no longer holds, which is what a reader
            // sees after a rebase that kept the watermark.
            var result = await persistence.AdvanceCronScheduleAsync(
                _Advance(cronId, seeded) with
                {
                    ObservedNextDueUtc = seeded.NextDueUtc.AddMinutes(-30),
                },
                ct
            );

            result.Should().BeNull("an advance derived from a replaced projection must not commit");
            await _AssertPositionUnchangedAsync(cronId, seeded, ct);
        });

    [Fact]
    public virtual Task dispatch_that_read_before_a_rebase_loses_the_fence_after_it() =>
        _RunWithCronAsync(
            "dispatch-after-rebase",
            async (persistence, cronId, dispatchRead, ct) =>
            {
                var rebasedProjection = dispatchRead.NextDueUtc.AddSeconds(-30);

                var rebased = await persistence.AdvanceCronScheduleAsync(
                    _Advance(cronId, dispatchRead) with
                    {
                        ReconciledThroughUtc = dispatchRead.ReconciledThroughUtc,
                        NextDueUtc = rebasedProjection,
                        EvaluationFingerprint = "fingerprint-rebased",
                    },
                    ct
                );
                rebased.Should().NotBeNull();

                var dispatch = await persistence.MaterializeCronScheduleOccurrenceAsync(
                    _Materialization(cronId, dispatchRead),
                    ct
                );

                dispatch.Outcome.Should().Be(CronScheduleMaterializationOutcome.LostFence);
                (await fixture.CountCronOccurrencesAsync(ct)).Should().Be(0);
                _AssertPositionCloseTo(
                    await fixture.ReadCronSchedulePositionAsync(cronId, ct),
                    dispatchRead.ReconciledThroughUtc,
                    rebasedProjection
                );
            },
            reconciledThroughOffsetSeconds: -600,
            nextDueOffsetSeconds: -300
        );

    [Fact]
    public virtual Task materialization_stamps_the_fingerprint_of_the_rules_it_evaluated() =>
        _RunWithCronAsync(
            "materialize-fingerprint",
            async (persistence, cronId, seeded, ct) =>
            {
                var materialization = _Materialization(cronId, seeded);

                var result = await persistence.MaterializeCronScheduleOccurrenceAsync(
                    materialization with
                    {
                        Advance = materialization.Advance with { EvaluationFingerprint = "fingerprint-local" },
                    },
                    ct
                );

                result.Outcome.Should().Be(CronScheduleMaterializationOutcome.OccurrenceCreated);
                (await persistence.GetCronJobByIdAsync(cronId, ct))!
                    .EvaluationFingerprint.Should()
                    .Be("fingerprint-local");
            },
            reconciledThroughOffsetSeconds: -600,
            nextDueOffsetSeconds: -300
        );

    [Fact]
    public virtual Task advance_with_a_stale_schedule_revision_changes_nothing() =>
        _RunWithCronAsync(
            "advance-stale-revision",
            async (persistence, cronId, seeded, ct) =>
            {
                var result = await persistence.AdvanceCronScheduleAsync(
                    _Advance(cronId, seeded, expectedScheduleRevision: 6L),
                    ct
                );

                result
                    .Should()
                    .BeNull(
                        "a node holding a superseded definition snapshot must not apply a position derived from it"
                    );
                await _AssertPositionUnchangedAsync(cronId, seeded, ct);
            },
            scheduleRevision: 7L
        );

    [Fact]
    public virtual Task advance_against_a_paused_definition_changes_nothing() =>
        _RunWithCronAsync(
            "advance-paused",
            async (persistence, cronId, seeded, ct) =>
            {
                var result = await persistence.AdvanceCronScheduleAsync(_Advance(cronId, seeded), ct);

                result
                    .Should()
                    .BeNull("a paused definition must not advance even when its projection is long past due");
                await _AssertPositionUnchangedAsync(cronId, seeded, ct);
            },
            isPaused: true,
            nextDueOffsetSeconds: -300
        );

    [Fact]
    public virtual Task concurrent_advances_from_the_same_watermark_produce_exactly_one_winner() =>
        _RunWithCronAsync("advance-race", async (persistence, cronId, seeded, ct) =>
        {
            // Every racer submits the SAME observed watermark and the SAME target, exactly as N scheduler nodes waking
            // together would. Racing them concurrently is the point — sequential calls would prove nothing about the fence.
            const int racers = 8;
            var advance = _Advance(cronId, seeded);

            var results = await Task.WhenAll(
                Enumerable
                    .Range(0, racers)
                    .Select(async _ =>
                    {
                        await Task.Yield();
                        return await persistence.AdvanceCronScheduleAsync(advance, ct);
                    })
            );

            results
                .Count(result => result is not null)
                .Should()
                .Be(1, "the watermark compare-and-advance must serialize concurrent nodes down to a single winner");
        });

    [Fact]
    public virtual async Task advancing_one_definition_leaves_a_sibling_untouched()
    {
        var ct = AbortToken;
        await using var host = await fixture.StartHostAsync("advance-sibling", start: false, cancellationToken: ct);
        var (advancedId, advancedBefore) = await _SeedAndReadCronAsync("advance-sibling-a", cancellationToken: ct);
        var (siblingId, siblingBefore) = await _SeedAndReadCronAsync("advance-sibling-b", cancellationToken: ct);

        var result = await host.Persistence.AdvanceCronScheduleAsync(_Advance(advancedId, advancedBefore), ct);

        result.Should().NotBeNull();
        await _AssertPositionUnchangedAsync(siblingId, siblingBefore, ct);
    }

    /// <summary>
    /// Due-ness belongs to the store. A node whose wall clock runs two hours fast must not advance a definition the
    /// database does not yet consider due, and must still advance one the database says is overdue — and the instant it
    /// is handed back must be the store's, not its own.
    /// </summary>
    [Fact]
    public virtual async Task due_ness_and_the_returned_instant_follow_the_database_clock_not_a_skewed_node_clock()
    {
        var ct = AbortToken;
        var skew = TimeSpan.FromHours(2);
        await using var host = await fixture.StartHostAsync(
            "advance-skew",
            start: false,
            timeProvider: new SkewedTimeProvider(skew),
            cancellationToken: ct
        );
        var persistence = host.Persistence;

        // Due in 30 minutes per the STORE. The +2h node thinks this is long past due; the store must refuse it.
        var (notYetDueId, notYetDue) = await _SeedAndReadCronAsync(
            "advance-skew-future",
            nextDueOffsetSeconds: 1800,
            cancellationToken: ct
        );

        var refused = await persistence.AdvanceCronScheduleAsync(
            _Advance(notYetDueId, notYetDue, requireProjectionDue: true),
            ct
        );

        refused
            .Should()
            .BeNull(
                "a node whose clock runs {0} fast must not advance a definition the database does not consider due",
                skew
            );
        await _AssertPositionUnchangedAsync(notYetDueId, notYetDue, ct);

        // Overdue by 5 minutes per the store: the same skewed node must still advance it.
        var (overdueId, overdue) = await _SeedAndReadCronAsync(
            "advance-skew-past",
            reconciledThroughOffsetSeconds: -600,
            nextDueOffsetSeconds: -300,
            cancellationToken: ct
        );

        var accepted = await persistence.AdvanceCronScheduleAsync(
            _Advance(overdueId, overdue, requireProjectionDue: true),
            ct
        );

        accepted.Should().NotBeNull("the database considers this definition overdue, so the advance must succeed");

        // The decisive outcome assertion: had the store instant come from this node, it would be ~2h ahead.
        accepted!
            .StoreUtcNow.Should()
            .BeCloseTo(
                DateTime.UtcNow,
                TimeSpan.FromMinutes(5),
                "the returned instant must be the store's; the node's own clock is {0} fast",
                skew
            );
        accepted
            .StoreUtcNow.Should()
            .BeBefore(
                DateTime.UtcNow.Add(skew).AddMinutes(-30),
                "the returned instant must not carry this node's skew"
            );
    }

    [Fact]
    public virtual async Task materialization_survives_restart_and_the_idle_occurrence_is_claimed_later()
    {
        var ct = AbortToken;
        Guid cronId;
        CronScheduleMaterializationResult materialized;

        await using (
            var firstHost = await fixture.StartHostAsync(
                "materialize-before-restart",
                start: false,
                cancellationToken: ct
            )
        )
        {
            (cronId, var seeded) = await _SeedAndReadCronAsync(
                "materialize-restart",
                reconciledThroughOffsetSeconds: -600,
                nextDueOffsetSeconds: -300,
                cancellationToken: ct
            );

            materialized = await firstHost.Persistence.MaterializeCronScheduleOccurrenceAsync(
                _Materialization(cronId, seeded),
                ct
            );

            materialized.Outcome.Should().Be(CronScheduleMaterializationOutcome.OccurrenceCreated);
            materialized.SchedulePosition.Should().NotBeNull();
            materialized.OccurrenceId.Should().NotBeNull();
            (await fixture.CountCronOccurrencesAsync(ct)).Should().Be(1);
            var (status, owner) = await fixture.ReadCronOccurrenceAsync(materialized.OccurrenceId!.Value, ct);
            status.Should().Be((int)JobStatus.Idle);
            owner.Should().BeNull("materialization must not claim or lease the occurrence");
        }

        await using var restartedHost = await fixture.StartPeerHostAsync("materialize-after-restart", ct);
        var context = new JobManagerDispatchContext(cronId)
        {
            FunctionName = "materialize-restart",
            Expression = "* * * * *",
            ScheduleRevision = 0,
            OnNodeDeath = materialized.OnNodeDeath!.Value,
            NextCronOccurrence = new NextCronOccurrence(
                materialized.OccurrenceId!.Value,
                materialized.OccurrenceCreatedAt!.Value
            ),
        };

        var claimed = await restartedHost
            .Persistence.QueueCronJobOccurrencesAsync(
                (materialized.SchedulePosition!.ReconciledThroughUtc, [context]),
                ct
            )
            .ToArrayAsync(ct);

        claimed.Should().ContainSingle();
        claimed[0].Id.Should().Be(materialized.OccurrenceId.Value);
        var lease = await fixture.ReadCronOccurrenceClaimAsync(claimed[0].Id, ct);
        JobsCoordinationFixtureExtensions
            .ActiveHolder(lease)
            .Should()
            .NotBeNull("the restarted node must own the later claim");
        lease.ExpiresAt.Should().NotBeNull("the later claim owns the lease stamp");
    }

    /// <summary>
    /// Resuming a definition or editing its schedule stores the next occurrence ahead of its instant. The scheduler
    /// must sleep toward that row: a claim made on sight would run the job early.
    /// </summary>
    [Fact]
    public virtual async Task a_stored_occurrence_due_later_is_not_claimed_by_the_scheduler_poll()
    {
        var ct = AbortToken;
        await using var host = await fixture.StartHostAsync("stored-future", ct);
        var (cronId, seeded) = await _SeedAndReadCronAsync(
            JobsCoordinationFixtureExtensions.CoordinatedFunctionName,
            nextDueOffsetSeconds: 600,
            cancellationToken: ct
        );
        var occurrenceId = Guid.NewGuid();
        await fixture.SeedCronOccurrenceAsync(
            occurrenceId,
            cronId,
            (int)JobStatus.Idle,
            ownerId: null,
            NodeDeathPolicy.Retry,
            lockedUntil: null,
            seeded.NextDueUtc,
            ct
        );

        var (wake, functions) = await host.Services.GetRequiredService<IInternalJobManager>().GetNextJobs(ct);

        functions.Should().BeEmpty();
        wake.WakeAtStoreUtc.Should().NotBeNull();
        wake.Remaining.Should().BeGreaterThan(TimeSpan.FromMinutes(9));
        (await fixture.ReadCronOccurrenceAsync(occurrenceId, ct)).Should().Be(((int)JobStatus.Idle, (string?)null));
    }

    [Fact]
    public virtual Task concurrent_materializations_commit_one_position_and_one_occurrence() =>
        _RunWithCronAsync(
            "materialize-race",
            async (persistence, cronId, seeded, ct) =>
            {
                var materialization = _Materialization(cronId, seeded);

                var results = await Task.WhenAll(
                    Enumerable
                        .Range(0, 8)
                        .Select(async _ =>
                        {
                            await Task.Yield();
                            return await persistence.MaterializeCronScheduleOccurrenceAsync(materialization, ct);
                        })
                );

                results.Count(x => x.Outcome == CronScheduleMaterializationOutcome.OccurrenceCreated).Should().Be(1);
                results.Count(x => x.Outcome == CronScheduleMaterializationOutcome.LostFence).Should().Be(7);
                (await fixture.CountCronOccurrencesAsync(ct)).Should().Be(1);
            },
            reconciledThroughOffsetSeconds: -600,
            nextDueOffsetSeconds: -300
        );

    [Fact]
    public virtual Task terminal_occurrence_is_an_explicit_committed_outcome_without_rematerialization() =>
        _RunWithCronAsync(
            "materialize-terminal",
            async (persistence, cronId, seeded, ct) =>
            {
                var occurrenceId = Guid.NewGuid();
                await fixture.SeedCronOccurrenceAsync(
                    occurrenceId,
                    cronId,
                    (int)JobStatus.Succeeded,
                    ownerId: null,
                    NodeDeathPolicy.Retry,
                    lockedUntil: null,
                    seeded.NextDueUtc,
                    ct
                );

                var result = await persistence.MaterializeCronScheduleOccurrenceAsync(
                    _Materialization(cronId, seeded),
                    ct
                );

                result.Outcome.Should().Be(CronScheduleMaterializationOutcome.OccurrenceAlreadyTerminal);
                result.OccurrenceId.Should().Be(occurrenceId);
                _AssertPositionCloseTo(result.SchedulePosition!, seeded.NextDueUtc, seeded.NextDueUtc.AddMinutes(1));
                (await fixture.CountCronOccurrencesAsync(ct)).Should().Be(1);
                (await fixture.ReadCronOccurrenceAsync(occurrenceId, ct)).Status.Should().Be((int)JobStatus.Succeeded);
                _AssertPositionCloseTo(
                    await fixture.ReadCronSchedulePositionAsync(cronId, ct),
                    seeded.NextDueUtc,
                    seeded.NextDueUtc.AddMinutes(1)
                );
            },
            reconciledThroughOffsetSeconds: -600,
            nextDueOffsetSeconds: -300
        );

    [Fact]
    public virtual Task existing_non_terminal_occurrence_is_reused_and_position_advances() =>
        _RunWithCronAsync(
            "materialize-existing",
            async (persistence, cronId, seeded, ct) =>
            {
                var occurrenceId = Guid.NewGuid();
                await fixture.SeedCronOccurrenceAsync(
                    occurrenceId,
                    cronId,
                    (int)JobStatus.Idle,
                    ownerId: null,
                    NodeDeathPolicy.Retry,
                    lockedUntil: null,
                    seeded.NextDueUtc,
                    ct
                );

                var result = await persistence.MaterializeCronScheduleOccurrenceAsync(
                    _Materialization(cronId, seeded),
                    ct
                );

                result.Outcome.Should().Be(CronScheduleMaterializationOutcome.OccurrenceExists);
                result.OccurrenceId.Should().Be(occurrenceId);
                result.OccurrenceCreatedAt.Should().NotBeNull();
                _AssertPositionCloseTo(result.SchedulePosition!, seeded.NextDueUtc, seeded.NextDueUtc.AddMinutes(1));
                (await fixture.CountCronOccurrencesAsync(ct)).Should().Be(1);
                _AssertPositionCloseTo(
                    await fixture.ReadCronSchedulePositionAsync(cronId, ct),
                    seeded.NextDueUtc,
                    seeded.NextDueUtc.AddMinutes(1)
                );
            },
            reconciledThroughOffsetSeconds: -600,
            nextDueOffsetSeconds: -300
        );

    [Fact]
    public virtual async Task failure_after_the_position_update_rolls_back_position_and_occurrence()
    {
        var ct = AbortToken;
        var fault = new FailAfterCronPositionUpdateInterceptor();
        await using var host = await fixture.StartInterceptedHostAsync(
            "materialize-rollback",
            fault,
            start: false,
            cancellationToken: ct
        );
        var (cronId, seeded) = await _SeedAndReadCronAsync(
            "materialize-rollback",
            reconciledThroughOffsetSeconds: -600,
            nextDueOffsetSeconds: -300,
            cancellationToken: ct
        );
        fault.Arm();

        var action = () =>
            host.Persistence.MaterializeCronScheduleOccurrenceAsync(_Materialization(cronId, seeded), ct);

        await action.Should().ThrowAsync<InvalidOperationException>().WithMessage("Injected materialization failure.");
        await _AssertPositionUnchangedAsync(cronId, seeded, ct);
        (await fixture.CountCronOccurrencesAsync(ct)).Should().Be(0);
    }

    [Fact]
    public virtual async Task stale_and_future_materializations_are_distinct_no_mutation_outcomes()
    {
        var ct = AbortToken;
        await using var host = await fixture.StartHostAsync("materialize-refused", start: false, cancellationToken: ct);
        var (staleId, stale) = await _SeedAndReadCronAsync(
            "materialize-stale",
            scheduleRevision: 7,
            reconciledThroughOffsetSeconds: -600,
            nextDueOffsetSeconds: -300,
            cancellationToken: ct
        );
        var (futureId, future) = await _SeedAndReadCronAsync(
            "materialize-future",
            reconciledThroughOffsetSeconds: 0,
            nextDueOffsetSeconds: 1800,
            cancellationToken: ct
        );

        var staleMaterialization = _Materialization(staleId, stale);
        var staleResult = await host.Persistence.MaterializeCronScheduleOccurrenceAsync(
            staleMaterialization with
            {
                Advance = staleMaterialization.Advance with { ExpectedScheduleRevision = 6 },
            },
            ct
        );
        var futureMaterialization = _Materialization(futureId, future);
        var futureResult = await host.Persistence.MaterializeCronScheduleOccurrenceAsync(
            futureMaterialization with
            {
                Advance = futureMaterialization.Advance with { RequireProjectionDue = false },
            },
            ct
        );

        staleResult.Outcome.Should().Be(CronScheduleMaterializationOutcome.LostFence);
        futureResult
            .Outcome.Should()
            .Be(CronScheduleMaterializationOutcome.NotDue, "materialization is intrinsically due-gated");
        (await fixture.CountCronOccurrencesAsync(ct)).Should().Be(0);
        await _AssertPositionUnchangedAsync(staleId, stale, ct);
        await _AssertPositionUnchangedAsync(futureId, future, ct);
    }

    [Fact]
    public virtual Task cancellation_before_materialization_changes_neither_position_nor_occurrences() =>
        _RunWithCronAsync(
            "materialize-cancelled",
            async (persistence, cronId, seeded, ct) =>
            {
                using var cancellation = new CancellationTokenSource();
                await cancellation.CancelAsync();

                var action = () =>
                    persistence.MaterializeCronScheduleOccurrenceAsync(
                        _Materialization(cronId, seeded),
                        cancellation.Token
                    );

                await action.Should().ThrowAsync<OperationCanceledException>();
                await _AssertPositionUnchangedAsync(cronId, seeded, ct);
                (await fixture.CountCronOccurrencesAsync(ct)).Should().Be(0);
            },
            reconciledThroughOffsetSeconds: -600,
            nextDueOffsetSeconds: -300
        );

    /// <summary>
    /// AE10: an occurrence at the projection instant that already reached a terminal status is invisible to the
    /// claimable-row reuse read and no longer covered by the filtered unique index, so without an explicit guard
    /// materialization would insert a second run for an instant that already executed. The claim path must step
    /// past the occupied instant and leave the terminal row undisturbed.
    /// </summary>
    [Fact]
    public virtual async Task queueing_an_instant_with_a_terminal_occurrence_materializes_nothing()
    {
        var ct = AbortToken;
        // StartAsync, unlike the advance and materialize scenarios above: the claim path stamps ownership, and
        // ClaimCronJobOccurrencesAsync bails at its first statement when TryGetStampOwner finds no membership
        // identity. Without a started host this returns empty before ever reading the occupied instant, and the
        // assertion below passes for a reason unrelated to the guard it exists to hold.
        await using var host = await fixture.StartHostAsync("occupied-instant", ct);

        var cronId = Guid.NewGuid();
        await fixture.SeedCronJobAsync(cronId, "occupied-instant", "* * * * *", NodeDeathPolicy.Retry, ct);

        // Whole seconds: PostgreSQL materializes DateTime at microsecond granularity, so a tick-precision instant
        // would miss the guard's equality predicate and the scenario would report "materialized" for a reason
        // that has nothing to do with the terminal row.
        var now = DateTime.UtcNow;
        var executionTime = new DateTime(
            now.Year,
            now.Month,
            now.Day,
            now.Hour,
            now.Minute,
            now.Second,
            DateTimeKind.Utc
        ).AddMinutes(-1);
        var occurrenceId = Guid.NewGuid();
        await fixture.SeedCronOccurrenceAsync(
            occurrenceId,
            cronId,
            (int)JobStatus.Succeeded,
            ownerId: null,
            NodeDeathPolicy.Retry,
            lockedUntil: null,
            executionTime,
            ct
        );

        var context = new JobManagerDispatchContext(cronId)
        {
            FunctionName = "occupied-instant",
            Expression = "* * * * *",
            OnNodeDeath = NodeDeathPolicy.Retry,
            NextCronOccurrence = null,
        };

        (await host.Persistence.QueueCronJobOccurrencesAsync((executionTime, [context]), ct).ToArrayAsync(ct))
            .Should()
            .BeEmpty("the succeeded occurrence already stands for this instant — re-running it would double-fire");

        (await fixture.CountCronOccurrencesAsync(ct))
            .Should()
            .Be(1, "suppressing the fire means no second row at the instant, not merely an empty claim result");

        var (status, owner) = await fixture.ReadCronOccurrenceAsync(occurrenceId, ct);
        status.Should().Be((int)JobStatus.Succeeded, "the existing terminal row is left undisturbed");
        owner.Should().BeNull();
    }

    /// <summary>
    /// On the attribute-driven path: a stored projection derived under the OLD expression must not survive a
    /// code-defined expression change — a yearly→minutes edit would otherwise stay dormant until the stale
    /// projection came due. Migrate resets the position to the uninitialized sentinel so the next wake re-derives
    /// it by the creation rule under the new expression.
    /// </summary>
    [Fact]
    public virtual async Task migrate_resets_the_position_when_the_code_defined_expression_changes()
    {
        var ct = AbortToken;
        await using var host = await fixture.StartHostAsync("migrate-reset", start: false, cancellationToken: ct);

        // A row the default owner seeded earlier, so the reconcile matches it by id rather than leaving it as a
        // runtime row.
        var cronId = JobsSeedId.ForCronSeed(JobsSeedId.DefaultOwner, "migrate-reset");
        await fixture.SeedCronJobAsync(
            cronId,
            "migrate-reset",
            "0 0 3 1 1 *",
            NodeDeathPolicy.Retry,
            ct,
            initIdentifier: JobsSeedId.CronSeedMarker(JobsSeedId.DefaultOwner, "migrate-reset")
        );
        var before = await fixture.ReadCronSchedulePositionAsync(cronId, ct);
        before.NextDueUtc.Should().NotBe(default, "the seeded definition carries an initialized position");

        await host.Persistence.MigrateDefinedCronJobsAsync(
            JobsSeedId.DefaultOwner,
            [
                CronSeedDefinition.ForCronFunction(
                    JobsSeedId.DefaultOwner,
                    "migrate-reset",
                    "0 */5 * * * *",
                    MissedRunPolicy.Coalesce,
                    JobsRecoveryDefaults.MissedRunGraceSeconds,
                    CronOverlapPolicy.Allow
                ),
            ],
            ct
        );

        var after = await fixture.ReadCronSchedulePositionAsync(cronId, ct);
        after
            .ReconciledThroughUtc.Should()
            .Be(default, "the stale position must be re-derived under the new expression, not kept");
        after.NextDueUtc.Should().Be(default, "the projection was derived under the old expression");
    }

    [Fact]
    public virtual async Task dispatch_selection_excludes_definitions_with_durable_fingerprint_defer_state()
    {
        var ct = AbortToken;
        await using var host = await fixture.StartHostAsync(
            "dispatch-defer-filter",
            start: false,
            cancellationToken: ct
        );
        var now = DateTime.UtcNow;
        var deferred = new CronJobEntity
        {
            Id = Guid.NewGuid(),
            Function = "deferred",
            Expression = "0 * * * * *",
            ReconciledThroughUtc = now.AddHours(-2),
            NextDueUtc = now.AddHours(-1),
            EvaluationFingerprint = "stale",
            FingerprintFailureCount = 1,
            FingerprintRetryAfterUtc = now.AddMinutes(-1),
        };
        var healthy = new CronJobEntity
        {
            Id = Guid.NewGuid(),
            Function = "healthy",
            Expression = "0 * * * * *",
            ReconciledThroughUtc = now,
            NextDueUtc = now.AddMinutes(5),
            EvaluationFingerprint = "current",
        };
        (await host.Persistence.InsertCronJobsAsync([deferred, healthy], ct)).Should().Be(2);

        var result = await host.Persistence.GetEarliestCronDispatchCandidatesAsync(limit: 64, after: null, ct);

        result.Should().NotBeNull();
        result!.Candidates.Should().ContainSingle().Which.CronJobId.Should().Be(healthy.Id);
    }

    /// <summary>
    /// R6a: the candidate cursor must be applied INSIDE the query, before the limit truncates it. A provider that
    /// truncates first and drops the resumed rows afterwards passes a single-page test and still starves the caller —
    /// so this places more excluded definitions than one page holds ahead of the healthy one and asserts the healthy
    /// one is reached.
    /// </summary>
    [Fact]
    public virtual async Task dispatch_selection_resumes_past_a_full_page_of_excluded_definitions()
    {
        var ct = AbortToken;
        await using var host = await fixture.StartHostAsync(
            "dispatch-candidate-cursor",
            start: false,
            cancellationToken: ct
        );
        var persistence = host.Persistence;
        var now = DateTime.UtcNow;
        const int pageSize = 8;

        // Every excluded definition sorts strictly before the healthy one, so nothing but a resumed read reaches it.
        var excluded = Enumerable
            .Range(0, pageSize * 3)
            .Select(index => new CronJobEntity
            {
                Id = Guid.NewGuid(),
                Function = "excluded",
                Expression = "0 * * * * *",
                ReconciledThroughUtc = now,
                NextDueUtc = now.AddMinutes(index + 1),
                EvaluationFingerprint = "current",
            })
            .ToArray();
        var healthy = new CronJobEntity
        {
            Id = Guid.NewGuid(),
            Function = "healthy",
            Expression = "0 * * * * *",
            ReconciledThroughUtc = now,
            NextDueUtc = now.AddDays(1),
            EvaluationFingerprint = "current",
        };
        (await persistence.InsertCronJobsAsync([.. excluded, healthy], ct)).Should().Be(excluded.Length + 1);

        CronDispatchCandidateCursor? after = null;
        var pages = 0;
        CronDispatchCandidates? page;

        do
        {
            page = await persistence.GetEarliestCronDispatchCandidatesAsync(pageSize, after, ct);
            pages++;

            if (page is not { Candidates.Count: > 0 })
            {
                break;
            }

            // The ordering key of the page's last row, exactly as the scheduler's containment loop resumes.
            var last = page.Candidates[^1];
            after = new CronDispatchCandidateCursor(last.NextDueUtc, last.CronJobId);
        } while (page.Candidates.All(x => x.CronJobId != healthy.Id) && pages <= excluded.Length);

        page.Should().NotBeNull();
        page!
            .Candidates.Select(x => x.CronJobId)
            .Should()
            .Contain(
                healthy.Id,
                "a resumed read must move past the definitions already examined instead of re-reading the same page"
            );
        pages.Should().Be(4, "three full pages of excluded definitions precede the page carrying the healthy one");
    }

    // ---------------------------------------------------------------------------------------------------------
    // #817 — the schedule position is seeded at CREATION, from the store's clock, inside the inserting transaction.
    // ---------------------------------------------------------------------------------------------------------

    /// <summary>
    /// A definition created through <c>ICronJobManager</c> is positioned by the write itself, anchored on the store's
    /// instant — not left unpositioned for whichever node sees it first to anchor at THAT moment.
    /// </summary>
    /// <remarks>
    /// The node clock is skewed years away, so an anchor derived from <c>TimeProvider</c> is unmistakable. This is the
    /// outcome half; <see cref="a_coordinated_creation_is_anchored_at_insertion_not_at_transaction_start"/> is the
    /// mechanism half, and it is the decisive one — a transaction-start clock still lands near real time and would
    /// slip past the assertions here.
    /// </remarks>
    [Fact]
    public virtual async Task creating_a_definition_seeds_its_position_from_the_store_clock()
    {
        var ct = AbortToken;
        await using var host = await fixture.StartHostAsync(
            "seed-single",
            start: false,
            timeProvider: _FarBehindClock,
            cancellationToken: ct
        );

        var beforeInsert = await fixture.ReadStoreUtcNowAsync(ct);
        var definition = _Definition("0 0 * * * *");
        await host.CronJobs.AddAsync(definition, ct);
        var afterInsert = await fixture.ReadStoreUtcNowAsync(ct);

        var position = await fixture.ReadCronSchedulePositionAsync(definition.Id, ct);
        position
            .ReconciledThroughUtc.Should()
            .BeOnOrAfter(beforeInsert)
            .And.BeOnOrBefore(afterInsert, "the watermark is the store's instant at insertion, not this node's");
        position
            .NextDueUtc.Should()
            .BeAfter(position.ReconciledThroughUtc)
            .And.BeOnOrBefore(position.ReconciledThroughUtc.AddHours(1), "the projection is the next hourly tick");
    }

    /// <summary>The bulk path seeds every definition it writes, from one anchor, exactly as the single path does.</summary>
    [Fact]
    public virtual async Task creating_a_batch_of_definitions_seeds_every_position_from_the_store_clock()
    {
        var ct = AbortToken;
        await using var host = await fixture.StartHostAsync(
            "seed-batch",
            start: false,
            timeProvider: _FarBehindClock,
            cancellationToken: ct
        );

        var beforeInsert = await fixture.ReadStoreUtcNowAsync(ct);
        var hourly = _Definition("0 0 * * * *");
        var everyMinute = _Definition("0 * * * * *");
        await host.CronJobs.AddBatchAsync([hourly, everyMinute], ct);
        var afterInsert = await fixture.ReadStoreUtcNowAsync(ct);

        foreach (var id in (Guid[])[hourly.Id, everyMinute.Id])
        {
            var position = await fixture.ReadCronSchedulePositionAsync(id, ct);
            position.ReconciledThroughUtc.Should().BeOnOrAfter(beforeInsert).And.BeOnOrBefore(afterInsert);
            position.NextDueUtc.Should().BeAfter(position.ReconciledThroughUtc);
        }

        var minutePosition = await fixture.ReadCronSchedulePositionAsync(everyMinute.Id, ct);
        minutePosition
            .NextDueUtc.Should()
            .BeOnOrBefore(
                minutePosition.ReconciledThroughUtc.AddMinutes(1),
                "each definition's projection is derived from its own expression, not copied from a sibling"
            );
    }

    /// <summary>The coordinated write path seeds from the store too — it is the path with no node clock to fall back on.</summary>
    [Fact]
    public virtual async Task a_coordinated_creation_seeds_its_position_from_the_store_clock()
    {
        var ct = AbortToken;
        await fixture.ResetDatabaseAsync(ct);
        await using var host = new StartedJobsHost(
            fixture.BuildCoordinatedEnqueueHost<JobsDbContext>("seed-coordinated", timeProvider: _FarBehindClock),
            started: false
        );
        await JobsCoordinationFixtureExtensions.CreateJobsSchemaAsync(host.Host, ct);
        await host.Host.StartAsync(ct);
        host.MarkStarted();

        var definition = _Definition("0 0 * * * *");

        var beforeInsert = await fixture.ReadStoreUtcNowAsync(ct);
        await fixture.RunCoordinatedTransactionAsync(
            host.Services,
            async (_, unitOfWork, _, _, innerCt) =>
                _ = await unitOfWork.CronJobs<CronJobEntity>().AddAsync(definition, innerCt),
            ct
        );
        var afterInsert = await fixture.ReadStoreUtcNowAsync(ct);

        var position = await fixture.ReadCronSchedulePositionAsync(definition.Id, ct);
        position.ReconciledThroughUtc.Should().BeOnOrAfter(beforeInsert).And.BeOnOrBefore(afterInsert);
        position.NextDueUtc.Should().BeAfter(position.ReconciledThroughUtc);
    }

    /// <summary>
    /// R4a, the decisive guard. The coordinated write joins a transaction the caller already opened, and PostgreSQL
    /// freezes <c>now()</c> at transaction start — so an EF-translated clock would anchor the definition BEFORE it
    /// existed and manufacture an immediate false backlog for its missed-run policy to resolve. The anchor must come
    /// from the current-statement clock (<c>clock_timestamp()</c> / <c>SYSUTCDATETIME()</c>).
    /// </summary>
    /// <remarks>
    /// The gap is real elapsed time on purpose: it is the quantity under test, not a sequencing device. Nothing here
    /// waits for a signal — the transaction is deliberately made old, and the seed must reflect that.
    /// </remarks>
    [Fact]
    public virtual async Task a_coordinated_creation_is_anchored_at_insertion_not_at_transaction_start()
    {
        var ct = AbortToken;
        await using var host = await fixture.StartCoordinatedEnqueueHostAsync(
            "seed-old-transaction",
            cancellationToken: ct
        );
        var definition = _Definition("0 0 * * * *");
        DateTime transactionStart = default;
        DateTime beforeInsert = default;

        await fixture.RunCoordinatedTransactionAsync(
            host.Services,
            async (_, unitOfWork, connection, transaction, innerCt) =>
            {
                var manager = unitOfWork.CronJobs<CronJobEntity>();

                // The value an EF-translated DateTime.UtcNow resolves to inside this transaction. On PostgreSQL it
                // is pinned here for the transaction's whole life; reading it first is what makes the assertion
                // below a real measurement rather than a race.
                transactionStart = await _ReadEnlistedClockAsync(connection, transaction, innerCt);
                // real-wait: the transaction's age on the database's clock is the quantity under test (the seed must be the statement's instant, not the transaction start); a host fake cannot age a database transaction
                await Task.Delay(TimeSpan.FromSeconds(2), innerCt);
                beforeInsert = await fixture.ReadStoreUtcNowAsync(innerCt);
                await manager.AddAsync(definition, innerCt);
            },
            ct
        );

        var position = await fixture.ReadCronSchedulePositionAsync(definition.Id, ct);

        // Both sides are read from the store. A busy SQL Server's clock can fall 200 ms behind a delay the host timed,
        // so an instant computed as "transaction start plus that delay" can lie after the real insertion.
        beforeInsert
            .Should()
            .BeAfter(
                transactionStart.AddSeconds(1),
                "the transaction has to be old for the seed to tell the clocks apart"
            );
        position
            .ReconciledThroughUtc.Should()
            .BeOnOrAfter(
                beforeInsert,
                "the seed reads the statement clock, so an ambient transaction's age cannot make a definition "
                    + "look as though it existed before it was created"
            );
    }

    /// <summary>
    /// A definition whose next tick falls between its creation and the first scheduler poll — a window a process
    /// crash can widen arbitrarily — has that tick RECOVERED under its missed-run policy, not silently dropped.
    /// </summary>
    /// <remarks>
    /// The crash is modelled the way it is observable: the creating host goes away without ever polling, and a second
    /// host does the first selection. Without the seed the definition reaches that second host unpositioned, gets
    /// anchored at THAT moment, and the tick in between is gone with no trace — no occurrence, no recovery record,
    /// nothing to alert on.
    /// </remarks>
    [Fact]
    public virtual async Task a_tick_between_creation_and_the_first_poll_is_recovered_not_skipped()
    {
        var ct = AbortToken;
        Guid definitionId;
        DateTime seededNextDueUtc;

        // The creating process. It never polls; it writes the definition and disappears.
        await using (var creator = await fixture.StartHostAsync("ae3-creator", start: false, cancellationToken: ct))
        {
            var definition = _Definition("* * * * * *");
            await creator.CronJobs.AddAsync(definition, ct);

            definitionId = definition.Id;
            var seeded = await fixture.ReadCronSchedulePositionAsync(definitionId, ct);
            seededNextDueUtc = seeded.NextDueUtc;
        }

        // Let the seeded tick fall due, then hand the definition to a process that never saw it created.
        var untilTick = seededNextDueUtc - await fixture.ReadStoreUtcNowAsync(ct);
        if (untilTick > TimeSpan.Zero)
        {
            // real-wait: the seeded tick falls due on the database's clock (its now is read just above), which no host fake moves
            await Task.Delay(untilTick + TimeSpan.FromMilliseconds(300), ct);
        }

        await using var restarted = await fixture.StartPeerHostAsync("ae3-restarted", ct);
        var internalManager = restarted.Services.GetRequiredService<IInternalJobManager>();
        await internalManager.GetNextJobs(ct);

        var occurrences = await restarted.Persistence.GetAllCronJobOccurrencesAsync(
            x => x.CronJobId == definitionId,
            ct
        );
        occurrences
            .Should()
            .ContainSingle(
                "the tick seeded at creation is the one this poll owes, so it fires exactly once and is not "
                    + "anchored away by the first node to see the definition"
            )
            .Which.ExecutionTime.Should()
            .BeCloseTo(
                seededNextDueUtc,
                _Tolerance,
                "the occurrence is the seeded tick itself, not some instant after the restart"
            );

        // At or past, not exactly at: whether the poll lands inside one tick (ordinary dispatch, watermark = the
        // tick) or after several (coalesce recovery, watermark = the recovery instant) is a latency detail. The
        // contract this test asserts is that the tick was ACCOUNTED FOR — the occurrence above proves it fired, and this
        // proves nothing will reconsider it.
        var position = await fixture.ReadCronSchedulePositionAsync(definitionId, ct);

        position
            .ReconciledThroughUtc.Should()
            .BeOnOrAfter(seededNextDueUtc, "the watermark moved through the tick it resolved");
    }

    private async Task _RunWithCronAsync(
        string nodeId,
        Func<
            IJobPersistenceProvider<TimeJobEntity, CronJobEntity>,
            Guid,
            CronSchedulePosition,
            CancellationToken,
            Task
        > scenario,
        bool isPaused = false,
        long scheduleRevision = 0L,
        int reconciledThroughOffsetSeconds = 0,
        int nextDueOffsetSeconds = 60
    )
    {
        var ct = AbortToken;
        await using var host = await fixture.StartHostAsync(nodeId, start: false, cancellationToken: ct);
        var (cronId, seeded) = await _SeedAndReadCronAsync(
            nodeId,
            isPaused,
            scheduleRevision,
            reconciledThroughOffsetSeconds,
            nextDueOffsetSeconds,
            ct
        );
        await scenario(host.Persistence, cronId, seeded, ct);
    }

    private async Task<(Guid CronId, CronSchedulePosition Position)> _SeedAndReadCronAsync(
        string function,
        bool isPaused = false,
        long scheduleRevision = 0L,
        int reconciledThroughOffsetSeconds = 0,
        int nextDueOffsetSeconds = 60,
        CancellationToken cancellationToken = default
    )
    {
        var cronId = Guid.NewGuid();
        await fixture.SeedCronJobAsync(
            cronId,
            function,
            "* * * * *",
            NodeDeathPolicy.Retry,
            cancellationToken,
            isPaused: isPaused,
            scheduleRevision: scheduleRevision,
            reconciledThroughOffsetSeconds: reconciledThroughOffsetSeconds,
            nextDueOffsetSeconds: nextDueOffsetSeconds
        );
        return (cronId, await fixture.ReadCronSchedulePositionAsync(cronId, cancellationToken));
    }

    private static CronScheduleAdvance _Advance(
        Guid cronJobId,
        CronSchedulePosition observed,
        bool requireProjectionDue = false,
        long expectedScheduleRevision = 0L
    ) =>
        new()
        {
            CronJobId = cronJobId,
            ObservedReconciledThroughUtc = observed.ReconciledThroughUtc,
            ObservedNextDueUtc = observed.NextDueUtc,
            ExpectedScheduleRevision = expectedScheduleRevision,
            ReconciledThroughUtc = observed.NextDueUtc,
            NextDueUtc = observed.NextDueUtc.AddMinutes(1),
            RequireProjectionDue = requireProjectionDue,
        };

    private static CronJobEntity _Definition(string expression) =>
        new()
        {
            Id = Guid.NewGuid(),
            Function = JobsCoordinationFixtureExtensions.CoordinatedFunctionName,
            Description = JobsCoordinationFixtureExtensions.CoordinatedFunctionName,
            Expression = expression,
            Request = [],
        };

    /// <summary>The clock an EF-translated <c>DateTime.UtcNow</c> resolves to inside the supplied transaction.</summary>
    private async Task<DateTime> _ReadEnlistedClockAsync(
        DbConnection connection,
        DbTransaction transaction,
        CancellationToken cancellationToken
    )
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"SELECT {fixture.EfTranslatedDatabaseClockSql}";

        var instant = (DateTime)(await command.ExecuteScalarAsync(cancellationToken))!;
        return instant.Kind == DateTimeKind.Utc ? instant : DateTime.SpecifyKind(instant, DateTimeKind.Utc);
    }

    private static CronScheduleMaterialization _Materialization(Guid cronJobId, CronSchedulePosition position) =>
        new()
        {
            Advance = _Advance(cronJobId, position, requireProjectionDue: true),
            ExecutionTimeUtc = position.NextDueUtc,
        };

    private static void _AssertPositionCloseTo(
        CronSchedulePosition actual,
        DateTime expectedReconciledThroughUtc,
        DateTime expectedNextDueUtc
    )
    {
        actual.ReconciledThroughUtc.Should().BeCloseTo(expectedReconciledThroughUtc, _Tolerance);
        actual.NextDueUtc.Should().BeCloseTo(expectedNextDueUtc, _Tolerance);
    }

    private static void _AssertPositionCloseTo(
        CronScheduleAdvanceResult actual,
        DateTime expectedReconciledThroughUtc,
        DateTime expectedNextDueUtc
    )
    {
        actual.ReconciledThroughUtc.Should().BeCloseTo(expectedReconciledThroughUtc, _Tolerance);
        actual.NextDueUtc.Should().BeCloseTo(expectedNextDueUtc, _Tolerance);
    }

    private async Task _AssertPositionUnchangedAsync(
        Guid cronJobId,
        CronSchedulePosition expected,
        CancellationToken cancellationToken
    ) =>
        _AssertPositionCloseTo(
            await fixture.ReadCronSchedulePositionAsync(cronJobId, cancellationToken),
            expected.ReconciledThroughUtc,
            expected.NextDueUtc
        );

    /// <summary>A TimeProvider deliberately offset from real time. Only <c>GetUtcNow</c> is exercised.</summary>
    private sealed class SkewedTimeProvider(TimeSpan offset) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UtcNow.Add(offset);
    }
}

internal sealed class FailAfterCronPositionUpdateInterceptor : DbCommandInterceptor
{
    private int _armed;
    private int _positionUpdated;

    public void Arm() => Interlocked.Exchange(ref _armed, 1);

    public override ValueTask<int> NonQueryExecutedAsync(
        DbCommand command,
        CommandExecutedEventData eventData,
        int result,
        CancellationToken cancellationToken = default
    )
    {
        _RecordPositionUpdate(command);
        return base.NonQueryExecutedAsync(command, eventData, result, cancellationToken);
    }

    public override ValueTask<DbDataReader> ReaderExecutedAsync(
        DbCommand command,
        CommandExecutedEventData eventData,
        DbDataReader result,
        CancellationToken cancellationToken = default
    )
    {
        _RecordPositionUpdate(command);
        return base.ReaderExecutedAsync(command, eventData, result, cancellationToken);
    }

    public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
        DbCommand command,
        CommandEventData eventData,
        InterceptionResult<DbDataReader> result,
        CancellationToken cancellationToken = default
    )
    {
        if (Volatile.Read(ref _positionUpdated) == 1)
        {
            throw new InvalidOperationException("Injected materialization failure.");
        }

        return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
    }

    private void _RecordPositionUpdate(DbCommand command)
    {
        if (
            Volatile.Read(ref _armed) == 1
            && command.CommandText.Contains("UPDATE", StringComparison.OrdinalIgnoreCase)
            && (
                command.CommandText.Contains("ReconciledThroughUtc", StringComparison.Ordinal)
                || command.CommandText.Contains("reconciled_through_utc", StringComparison.Ordinal)
            )
            && (
                command.CommandText.Contains("NextDueUtc", StringComparison.Ordinal)
                || command.CommandText.Contains("next_due_utc", StringComparison.Ordinal)
            )
        )
        {
            Interlocked.Exchange(ref _positionUpdated, 1);
        }
    }
}
