// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless;
using Headless.Coordination;
using Headless.Hosting;
using Headless.Jobs;
using Headless.Jobs.Coordination;
using Headless.Jobs.Internal;
using Headless.Jobs.Managers;
using Headless.Jobs.Provider;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

#pragma warning disable MA0015 // Specify the parameter name in ArgumentException
namespace Tests.Managers;

/// <summary>
/// The fingerprint sweep: detecting that a definition was positioned under schedule-interpretation rules that have
/// since changed, and re-projecting it from its kept watermark so every instant the new rules owe reaches the
/// missed-run policy.
/// </summary>
/// <remarks>
/// Staleness is simulated by persisting a fingerprint the running evaluator does not produce, which is exactly what a
/// tzdata update looks like from the store's side. That keeps the tests independent of whatever IANA data the host
/// ships — a test that only fails on certain CI images teaches nothing.
/// </remarks>
public sealed class CronFingerprintSweepTests : TestBase
{
    public sealed class FakeTimeJob : TimeJobEntity<FakeTimeJob>;

    public sealed class FakeCronJob : CronJobEntity;

    private const string _NodeA = "node-a";
    private const string _LocalDigest = "digest-local";
    private static readonly DateTime _Now = new(2026, 07, 26, 12, 00, 00, DateTimeKind.Utc);

    [Theory]
    [InlineData("stale-from-an-older-tzdata")]
    [InlineData(null)]
    public async Task should_rebase_a_stale_or_unfingerprinted_definition_and_keep_its_watermark(
        string? staleFingerprint
    )
    {
        var (manager, provider, _) = _Create();
        // Projection far in the future, so a due-ness-gated sweep would never look at it — yet current rules put
        // the real next occurrence within the minute.
        var definition = _Definition(fingerprint: staleFingerprint);
        await provider.InsertCronJobsAsync([definition], AbortToken);

        var result = await _SweepAsync(manager);

        result.Rebased.Should().Be(1);
        var after = await _GetAsync(provider, definition.Id);
        after
            .NextDueUtc.Should()
            .BeBefore(
                definition.NextDueUtc,
                "an occurrence the new rules moved earlier must not stay suppressed behind the stale later projection"
            );
        after.EvaluationFingerprint.Should().NotBeNull().And.NotBe(staleFingerprint);
        after
            .ReconciledThroughUtc.Should()
            .Be(
                definition.ReconciledThroughUtc,
                "a rebase keeps the watermark, so runs owed behind it still reach the missed-run policy"
            );
    }

    [Theory]
    [InlineData(-30 * 24)]
    [InlineData(1)]
    public async Task should_keep_the_watermark_and_project_the_first_occurrence_after_it(int watermarkOffsetHours)
    {
        var (manager, provider, _) = _Create();
        var watermark = _Now.AddHours(watermarkOffsetHours);
        var definition = _Definition(reconciledThrough: watermark);
        await provider.InsertCronJobsAsync([definition], AbortToken);

        await _SweepAsync(manager);

        var after = await _GetAsync(provider, definition.Id);
        after.ReconciledThroughUtc.Should().Be(watermark);
        after
            .NextDueUtc.Should()
            .Be(watermark.AddMinutes(1), "the projection is the first occurrence after the watermark");
    }

    [Fact]
    public async Task should_leave_runs_the_new_rules_owe_behind_the_watermark_to_the_missed_run_policy()
    {
        var (manager, provider, _) = _Create();
        // Hourly at :30. The watermark is 11:00 and the sweep runs at 12:00, so the new rules owe the 11:30 run.
        var watermark = _Now.AddHours(-1);
        var definition = _Definition(expression: "0 30 * * * *", reconciledThrough: watermark);
        await provider.InsertCronJobsAsync([definition], AbortToken);

        var result = await _SweepAsync(manager);

        result.Rebased.Should().Be(1);
        var after = await _GetAsync(provider, definition.Id);
        after.ReconciledThroughUtc.Should().Be(watermark);
        after.NextDueUtc.Should().Be(_Now.AddMinutes(-30));

        var pending = new CronScheduleCache(TimeZoneInfo.Utc).EvaluatePending(
            after.Expression,
            after.TimeZoneId,
            after.ReconciledThroughUtc,
            _Now,
            after.MissedRunGraceSeconds
        );
        pending.IsRecovery.Should().BeTrue("the owed run is past its grace, so dispatch routes it through the policy");
        pending.EarliestPendingUtc.Should().Be(_Now.AddMinutes(-30));
    }

    [Fact]
    public async Task should_park_the_projection_when_the_rules_place_no_further_occurrence()
    {
        var (manager, provider, _) = _Create();
        var definition = _Definition(expression: "0 0 0 30 2 *");
        await provider.InsertCronJobsAsync([definition], AbortToken);

        var result = await _SweepAsync(manager);

        result.Rebased.Should().Be(1);
        (await _GetAsync(provider, definition.Id)).NextDueUtc.Should().Be(DateTime.MaxValue);
    }

    [Fact]
    public async Task should_leave_a_positionless_definition_to_dispatch_which_positions_it_at_the_store_instant()
    {
        var (manager, provider, _) = _Create();
        var definition = _Definition(
            nextDue: DateTime.MinValue,
            fingerprint: "another-nodes-rules",
            reconciledThrough: DateTime.MinValue
        );
        await provider.InsertCronJobsAsync([definition], AbortToken);

        var result = await _SweepAsync(manager);

        result.Rebased.Should().Be(0, "rebasing from an unset watermark would replay the definition's whole history");
        var swept = await _GetAsync(provider, definition.Id);
        swept.ReconciledThroughUtc.Should().Be(default);
        swept.NextDueUtc.Should().Be(default);

        await manager.GetNextJobs(AbortToken);

        var positioned = await _GetAsync(provider, definition.Id);
        positioned.ReconciledThroughUtc.Should().Be(_Now, "the creation rule positions it at the store instant");
        positioned.NextDueUtc.Should().Be(_Now.AddMinutes(1));
        positioned
            .EvaluationFingerprint.Should()
            .Be(new CronScheduleCache(TimeZoneInfo.Utc).ComputeEvaluationFingerprint(timeZoneId: null));
        (await provider.GetAllCronJobOccurrencesAsync(null, AbortToken))
            .Should()
            .BeEmpty("nothing before the store instant is treated as missed");
    }

    [Fact]
    public async Task should_not_touch_a_definition_whose_fingerprint_is_current()
    {
        var (manager, provider, _) = _Create();
        var current = new CronScheduleCache(TimeZoneInfo.Utc).ComputeEvaluationFingerprint(timeZoneId: null);
        var definition = _Definition(fingerprint: current);
        await provider.InsertCronJobsAsync([definition], AbortToken);

        var result = await _SweepAsync(manager);

        result.Rebased.Should().Be(0);
        (await _GetAsync(provider, definition.Id))
            .NextDueUtc.Should()
            .Be(definition.NextDueUtc, "matching rules means there is nothing to re-derive");
    }

    [Fact]
    public async Task should_lose_the_fence_to_a_concurrent_definition_transition()
    {
        var (manager, provider, _) = _Create();
        var definition = _Definition();
        await provider.InsertCronJobsAsync([definition], AbortToken);

        // A pause commits between the sweep's read and its write: the revision moves, so the rebase must lose.
        await provider.PauseCronJobAsync(definition.Id, new DateTimeOffset(_Now, TimeSpan.Zero), AbortToken);

        var result = await _SweepAsync(manager);

        result
            .Rebased.Should()
            .Be(0, "a paused definition is not selectable, and a newer transition always wins the fence");
        (await _GetAsync(provider, definition.Id))
            .IsPaused.Should()
            .BeTrue("the sweep must not resurrect or clobber a newer transition");
    }

    /// <summary>
    /// The store applies the batch limit BEFORE the manager can confirm whether a candidate is really stale, so any
    /// definition that is permanently a candidate consumes batch budget on every sweep, forever. A timezone missing
    /// from the known-fingerprint set produces exactly that, and it starves the definitions the sweep exists to fix.
    /// </summary>
    [Fact]
    public async Task should_not_let_definitions_in_other_time_zones_crowd_out_a_stale_one()
    {
        var (manager, provider, _) = _Create();
        var current = new CronScheduleCache(TimeZoneInfo.Utc).ComputeEvaluationFingerprint("America/New_York");
        var a = _Definition(fingerprint: current, id: _Id(1), timeZoneId: "America/New_York");
        var b = _Definition(fingerprint: current, id: _Id(2), timeZoneId: "America/New_York");
        var stale = _Definition(fingerprint: "stale-older-tzdata", id: _Id(3));
        await provider.InsertCronJobsAsync([a, b, stale], AbortToken);

        // A limit of 2 stands in for the default batch size with more zoned definitions than fit in one batch.
        var result = await _SweepAsync(manager, limit: 2);

        result
            .Rebased.Should()
            .Be(1, "the genuinely stale definition must be reached, not crowded out by current ones");
        (await _GetAsync(provider, stale.Id)).EvaluationFingerprint.Should().NotBe("stale-older-tzdata");
    }

    /// <summary>
    /// A zone this host cannot resolve is exactly what the tzdata update this sweep exists for can produce. Such a
    /// definition is permanently a candidate, so letting the resolve failure escape would abort every sweep at that
    /// row for good.
    /// </summary>
    [Fact]
    public async Task should_skip_an_unresolvable_time_zone_without_abandoning_the_sweep()
    {
        var (manager, provider, _) = _Create();
        var unresolvable = _Definition(id: _Id(1), timeZoneId: "Mars/Olympus");
        var healthy = _Definition(id: _Id(2));
        await provider.InsertCronJobsAsync([unresolvable, healthy], AbortToken);

        var result = await _SweepAsync(manager);

        result.Rebased.Should().Be(1, "the healthy definition is still rebased");
        (await _GetAsync(provider, healthy.Id)).EvaluationFingerprint.Should().NotBe("stale");
        (await _GetAsync(provider, unresolvable.Id))
            .EvaluationFingerprint.Should()
            .Be("stale", "a definition whose zone cannot be resolved here cannot be repositioned here either");
    }

    /// <summary>
    /// #830: whether a zone resolves is a property of the RUNNING HOST's timezone database, not of the definition, so
    /// one node with stale tzdata must not write the durable defer state that suppresses a definition fleet-wide.
    /// Every peer that resolves the zone keeps scheduling it.
    /// </summary>
    [Fact]
    public async Task should_not_durably_defer_a_definition_whose_time_zone_only_this_host_cannot_resolve()
    {
        var (manager, provider, _) = _Create();
        var unresolvable = _Definition(timeZoneId: "Mars/Olympus");
        await provider.InsertCronJobsAsync([unresolvable], AbortToken);

        var result = await _SweepAsync(manager);

        result.Deferred.Should().Be(0, "a per-host condition must never be recorded as a definitional one");
        result.SkippedNodeLocal.Should().Be(1, "the node reports what it could not evaluate without acting on it");
        var stored = await _GetAsync(provider, unresolvable.Id);
        stored
            .FingerprintRetryAfterUtc.Should()
            .BeNull("a durable retry boundary quarantines the definition on every node, not just this one");
        stored.FingerprintFailureCount.Should().Be(0);
    }

    /// <summary>
    /// The other side of the reclassification: an error every host reads the same way — an undefined policy, a
    /// negative grace, an unparseable expression, a blank zone identifier — still earns durable defer. Losing that
    /// would let a genuinely broken definition burn every node's poll forever.
    /// </summary>
    [Theory]
    [InlineData("blank-time-zone")]
    [InlineData("invalid-expression")]
    [InlineData("undefined-policy")]
    [InlineData("negative-grace")]
    public async Task should_still_durably_defer_a_definition_that_is_invalid_on_every_host(string defect)
    {
        var (manager, provider, _) = _Create();
        var invalid = _Definition();
        switch (defect)
        {
            case "blank-time-zone":
                invalid.TimeZoneId = "   ";
                break;
            case "invalid-expression":
                invalid.Expression = "not-a-cron-expression";
                break;
            case "undefined-policy":
                invalid.OnMissedRun = (MissedRunPolicy)97;
                break;
            default:
                invalid.MissedRunGraceSeconds = -1;
                break;
        }

        await provider.InsertCronJobsAsync([invalid], AbortToken);

        var result = await _SweepAsync(manager);

        result.Deferred.Should().Be(1);
        result.SkippedNodeLocal.Should().Be(0, "the defect is in the definition, not in this host");
        var stored = await _GetAsync(provider, invalid.Id);
        stored.FingerprintRetryAfterUtc.Should().NotBeNull();
        stored.FingerprintFailureCount.Should().Be(1);
    }

    [Fact]
    public async Task should_durably_defer_invalid_rows_without_starving_the_next_page()
    {
        var (manager, provider, _) = _Create();
        var invalidA = _Definition(id: _Id(1), expression: "not-a-cron-expression");
        var invalidB = _Definition(id: _Id(2));
        invalidB.OnMissedRun = (MissedRunPolicy)97;
        var healthy = _Definition(id: _Id(3));
        await provider.InsertCronJobsAsync([invalidA, invalidB, healthy], AbortToken);

        var first = await _SweepAsync(manager, limit: 2);
        var second = await _SweepAsync(
            manager,
            limit: 2,
            afterId: first.NextCursorId,
            throughId: first.SnapshotHighWatermarkId
        );

        first.Deferred.Should().Be(2);
        first.HasMore.Should().BeTrue();
        second.Rebased.Should().Be(1);
        var storedInvalid = await _GetAsync(provider, invalidA.Id);
        storedInvalid.FingerprintFailureCount.Should().Be(1);
        storedInvalid.FingerprintRetryAfterUtc.Should().NotBeNull();
        (await _GetAsync(provider, healthy.Id)).EvaluationFingerprint.Should().NotBe("stale");
    }

    [Fact]
    public async Task should_wrap_one_bounded_page_to_a_new_stale_low_id()
    {
        var (manager, provider, _) = _Create();
        var middle = _Definition(id: _Id(2));
        var high = _Definition(id: _Id(3));
        await provider.InsertCronJobsAsync([middle, high], AbortToken);
        var first = await _SweepAsync(manager, limit: 1);

        var low = _Definition(id: _Id(1));
        await provider.InsertCronJobsAsync([low], AbortToken);
        var wrapped = await _SweepAsync(
            manager,
            limit: 2,
            afterId: first.NextCursorId,
            throughId: first.SnapshotHighWatermarkId,
            allowWrap: true
        );

        wrapped.Rebased.Should().Be(2);
        (await _GetAsync(provider, low.Id)).EvaluationFingerprint.Should().NotBe("stale");
        (await _GetAsync(provider, high.Id)).EvaluationFingerprint.Should().NotBe("stale");
    }

    [Fact]
    public async Task should_return_a_wrapped_lookahead_after_an_exactly_full_forward_page()
    {
        var (manager, provider, _) = _Create();
        var low = _Definition(id: _Id(1));
        var middle = _Definition(id: _Id(3));
        var high = _Definition(id: _Id(4));
        await provider.InsertCronJobsAsync([low, middle, high], AbortToken);

        var forward = await _SweepAsync(manager, limit: 2, afterId: _Id(2), throughId: high.Id, allowWrap: true);
        var wrapped = await _SweepAsync(
            manager,
            limit: 2,
            afterId: forward.NextCursorId,
            throughId: forward.SnapshotHighWatermarkId,
            allowWrap: !forward.Wrapped
        );

        forward.Rebased.Should().Be(2);
        forward.HasMore.Should().BeTrue();
        forward.Wrapped.Should().BeFalse("the full forward page only probed the wrapped range");
        wrapped.Rebased.Should().Be(1);
        wrapped.Wrapped.Should().BeTrue();
        (await _GetAsync(provider, low.Id)).EvaluationFingerprint.Should().NotBe("stale");
    }

    [Fact]
    public async Task should_reject_a_non_positive_page_limit()
    {
        var (manager, _, _) = _Create();

        var act = () => manager.RebaseStaleFingerprintsAsync(0, cancellationToken: AbortToken);

        await act.Should().ThrowAsync<ArgumentOutOfRangeException>();
    }

    [Fact]
    public async Task should_back_off_deterministic_failures_exponentially_and_cap_at_24_hours()
    {
        var (_, provider, time) = _Create();
        var definition = _Definition(timeZoneId: "Mars/Olympus");
        await provider.InsertCronJobsAsync([definition], AbortToken);
        int[] expectedHours = [1, 2, 4, 8, 16, 24, 24];

        for (var index = 0; index < expectedHours.Length; index++)
        {
            var before = time.GetUtcNow().UtcDateTime;
            var accepted = await provider.DeferStaleFingerprintDefinitionAsync(_DeferRequest(definition), AbortToken);

            accepted.Should().BeTrue();
            var stored = await _GetAsync(provider, definition.Id);
            stored.FingerprintFailureCount.Should().Be(index + 1);
            stored.FingerprintRetryAfterUtc.Should().Be(before.AddHours(expectedHours[index]));
            time.Advance(TimeSpan.FromHours(expectedHours[index]) + TimeSpan.FromSeconds(1));
        }
    }

    [Fact]
    public async Task should_leave_defer_state_unchanged_when_the_defer_fence_is_lost()
    {
        var (_, provider, _) = _Create();
        var definition = _Definition(nextDue: _Now.AddDays(1));
        definition.FingerprintFailureCount = 2;
        definition.FingerprintRetryAfterUtc = _Now.AddHours(1);
        await provider.InsertCronJobsAsync([definition], AbortToken);

        var accepted = await provider.DeferStaleFingerprintDefinitionAsync(
            _DeferRequest(definition, expectedRevision: definition.ScheduleRevision + 1),
            AbortToken
        );

        accepted.Should().BeFalse();
        var stored = await _GetAsync(provider, definition.Id);
        stored.FingerprintFailureCount.Should().Be(2);
        stored.FingerprintRetryAfterUtc.Should().Be(_Now.AddHours(1));
    }

    [Fact]
    public async Task should_clear_defer_state_after_a_successful_rebase()
    {
        var (manager, provider, _) = _Create();
        var definition = _Definition(nextDue: _Now.AddDays(1));
        definition.FingerprintFailureCount = 3;
        definition.FingerprintRetryAfterUtc = _Now.AddMinutes(-1);
        await provider.InsertCronJobsAsync([definition], AbortToken);

        var result = await _SweepAsync(manager, limit: 1);

        result.Rebased.Should().Be(1);
        var stored = await _GetAsync(provider, definition.Id);
        stored.FingerprintFailureCount.Should().Be(0);
        stored.FingerprintRetryAfterUtc.Should().BeNull();
    }

    [Fact]
    public async Task should_propagate_provider_argument_failures_without_deferring_the_definition()
    {
        var definition = _Definition(nextDue: _Now.AddDays(1));
        var provider = _MockProvider([definition], _Page([definition], definition.Id, hasMore: false));
        provider
            .AdvanceCronScheduleAsync(default!, AbortToken)
            .ReturnsForAnyArgs<Task<CronScheduleAdvanceResult?>>(_ =>
                throw new ArgumentException("provider translation failed")
            );
        var manager = _CreateManager(provider);

        var act = () => _SweepAsync(manager, limit: 1);

        await act.Should().ThrowAsync<ArgumentException>().WithMessage("provider translation failed");
        await provider.DidNotReceiveWithAnyArgs().DeferStaleFingerprintDefinitionAsync(default!, AbortToken);
    }

    [Fact]
    public async Task should_load_current_fingerprints_once_per_multi_page_snapshot()
    {
        var first = _Definition(nextDue: _Now.AddDays(1), id: _Id(1));
        var second = _Definition(nextDue: _Now.AddDays(1), id: _Id(2));
        var provider = _MockProvider(
            [first, second],
            _Page([first], second.Id, hasMore: true),
            _Page([second], second.Id, hasMore: false)
        );
        var manager = _CreateManager(provider);

        var firstPage = await _SweepAsync(manager, limit: 1);
        await _SweepAsync(
            manager,
            limit: 1,
            afterId: firstPage.NextCursorId,
            throughId: firstPage.SnapshotHighWatermarkId
        );

        await provider.Received(1).GetAllCronJobExpressionsAsync(AbortToken);

        await _SweepAsync(manager, limit: 1);
        await provider.Received(2).GetAllCronJobExpressionsAsync(AbortToken);
    }

    [Fact]
    public async Task should_rebase_nothing_while_a_sweeping_peer_runs_other_rules_and_rebase_once_after_it_converges()
    {
        var membership = new SwitchableMembership(_Peer("digest-other"));
        var (manager, provider, _) = _Create(configure: _Gated(membership));
        var definition = _Definition();
        await provider.InsertCronJobsAsync([definition], AbortToken);

        var held = await _SweepAsync(manager);

        held.DeferralReason.Should().Be(CronFingerprintSweepDeferralReason.FleetDisagreement);
        held.Rebased.Should().Be(0);
        held.HasMore.Should().BeFalse("a deferred pass ends the drain instead of holding it open");
        (await _GetAsync(provider, definition.Id)).EvaluationFingerprint.Should().Be("stale");

        // The peer restarts on this node's rules.
        membership.Snapshot = [_Peer(_LocalDigest)];
        var agreed = await _SweepAsync(manager);
        var again = await _SweepAsync(manager);

        agreed.DeferralReason.Should().Be(CronFingerprintSweepDeferralReason.None);
        agreed.Rebased.Should().Be(1);
        again.Rebased.Should().Be(0, "the definition now carries the fleet's fingerprint");
    }

    [Fact]
    public async Task should_rebase_nothing_when_the_membership_snapshot_cannot_be_read()
    {
        var membership = new SwitchableMembership { Failure = new InvalidOperationException("store down") };
        var (manager, provider, _) = _Create(configure: _Gated(membership));
        await provider.InsertCronJobsAsync([_Definition()], AbortToken);

        var result = await _SweepAsync(manager);

        result.DeferralReason.Should().Be(CronFingerprintSweepDeferralReason.MembershipUnavailable);
        result.Rebased.Should().Be(0);
        result.HasMore.Should().BeFalse();
    }

    [Fact]
    public async Task should_rebase_on_the_in_memory_store_even_when_messaging_registered_a_membership()
    {
        var (manager, provider, _) = _Create(configure: static services =>
            services.AddSingleton<INodeMembership>(new NullNodeMembership())
        );
        await provider.InsertCronJobsAsync([_Definition()], AbortToken);

        var result = await _SweepAsync(manager);

        result
            .DeferralReason.Should()
            .Be(CronFingerprintSweepDeferralReason.None, "one process has no fleet to agree with");
        result.Rebased.Should().Be(1);
    }

    [Fact]
    public async Task should_drop_the_cached_known_fingerprints_when_a_pass_defers_mid_snapshot()
    {
        var first = _Definition(nextDue: _Now.AddDays(1), id: _Id(1));
        var second = _Definition(nextDue: _Now.AddDays(1), id: _Id(2));
        var provider = _MockProvider([first, second], _Page([first], second.Id, hasMore: true));
        var membership = new SwitchableMembership();
        var time = new FakeTimeProvider(new DateTimeOffset(_Now, TimeSpan.Zero));
        var manager = _CreateManager(provider, time, _BuildServices(time, configure: _Gated(membership)));

        var firstPage = await _SweepAsync(manager, limit: 1);
        membership.Snapshot = [_Peer("digest-other")];
        var deferred = await _SweepAsync(
            manager,
            limit: 1,
            afterId: firstPage.NextCursorId,
            throughId: firstPage.SnapshotHighWatermarkId
        );
        membership.Snapshot = [];
        await _SweepAsync(
            manager,
            limit: 1,
            afterId: firstPage.NextCursorId,
            throughId: firstPage.SnapshotHighWatermarkId
        );

        deferred.DeferralReason.Should().Be(CronFingerprintSweepDeferralReason.FleetDisagreement);
        await provider.Received(2).GetAllCronJobExpressionsAsync(AbortToken);
    }

    [Fact]
    public async Task should_wake_the_scheduler_for_the_earliest_rebased_projection()
    {
        var scheduler = Substitute.For<IJobsHostScheduler>();
        var (manager, provider, _) = _Create(scheduler: scheduler);
        // The scheduler sleeps toward the stale projections 20 days out; the new rules put one due now and one at
        // 12:30, and a definition with no further occurrence must not be what the scheduler is woken for.
        var everyMinute = _Definition();
        var hourly = _Definition(expression: "0 30 * * * *");
        var never = _Definition(expression: "0 0 0 30 2 *");
        await provider.InsertCronJobsAsync([hourly, never, everyMinute], AbortToken);

        var result = await _SweepAsync(manager);

        result.Rebased.Should().Be(3);
        scheduler.Received(1).RestartIfNeeded(_Now);
    }

    private static Guid _Id(int n) => new(n, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0);

    private static Task<CronFingerprintSweepResult> _SweepAsync(
        InternalJobsManager<FakeTimeJob, FakeCronJob> manager,
        int limit = 50,
        Guid? afterId = null,
        Guid? throughId = null,
        bool allowWrap = false
    ) =>
        manager.RebaseStaleFingerprintsAsync(
            limit: limit,
            afterId: afterId,
            throughId: throughId,
            allowWrap: allowWrap,
            cancellationToken: AbortToken
        );

    private static async Task<FakeCronJob> _GetAsync(
        JobsInMemoryPersistenceProvider<FakeTimeJob, FakeCronJob> provider,
        Guid id
    ) => (await provider.GetCronJobByIdAsync(id, AbortToken))!;

    private static CronFingerprintDeferRequest _DeferRequest(FakeCronJob definition, long? expectedRevision = null) =>
        new()
        {
            CronJobId = definition.Id,
            ExpectedScheduleRevision = expectedRevision ?? definition.ScheduleRevision,
            ObservedReconciledThroughUtc = definition.ReconciledThroughUtc,
            ObservedEvaluationFingerprint = definition.EvaluationFingerprint,
            InitialDelay = TimeSpan.FromHours(1),
            MaximumDelay = TimeSpan.FromHours(24),
        };

    private static CronFingerprintSweepPage _Page(FakeCronJob[] candidates, Guid highWatermark, bool hasMore) =>
        new()
        {
            Candidates = [.. candidates.Select(_Candidate)],
            StoreUtcNow = _Now,
            SnapshotHighWatermarkId = highWatermark,
            HasMore = hasMore,
        };

    private static IJobPersistenceProvider<FakeTimeJob, FakeCronJob> _MockProvider(
        FakeCronJob[] allDefinitions,
        params CronFingerprintSweepPage[] pages
    )
    {
        var provider = Substitute.For<IJobPersistenceProvider<FakeTimeJob, FakeCronJob>>();
        provider.GetAllCronJobExpressionsAsync(AbortToken).Returns(allDefinitions);
        provider.GetStaleFingerprintDefinitionsAsync(default!, AbortToken).ReturnsForAnyArgs(pages[0], pages[1..]);

        return provider;
    }

    private static NodeLivenessSnapshot _Peer(string digest) =>
        new(
            new NodeIdentity(new NodeId("peer"), new NodeIncarnation(1)),
            NodeLivenessState.Alive,
            Role: null,
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                [CronRulesDigest.DigestMetadataKey] = digest,
                [CronRulesDigest.FingerprintSweepMetadataKey] = "true",
            },
            DateTimeOffset.UnixEpoch
        );

    /// <summary>A membership whose snapshot a test can change between passes, as peers restart.</summary>
    private sealed class SwitchableMembership
    {
        public SwitchableMembership(params NodeLivenessSnapshot[] snapshot)
        {
            Snapshot = snapshot;
            Membership = Substitute.For<INodeMembership>();
            Membership
                .GetLivenessSnapshotAsync(AbortToken)
                .ReturnsForAnyArgs(_ =>
                    Failure is null
                        ? new ValueTask<IReadOnlyList<NodeLivenessSnapshot>>(Snapshot)
                        : ValueTask.FromException<IReadOnlyList<NodeLivenessSnapshot>>(Failure)
                );
        }

        public IReadOnlyList<NodeLivenessSnapshot> Snapshot { get; set; }

        public Exception? Failure { get; init; }

        public INodeMembership Membership { get; }
    }

    // The registrations the durable path adds: the gate, this node's published digest, and its owner identity.
    private static Action<IServiceCollection> _Gated(SwitchableMembership membership) =>
        services =>
        {
            services.AddSingleton(membership.Membership);
            services.AddSingleton(Substitute.For<IJobsOwnerIdentity>());
            services.Configure<CoordinationOptions>(options =>
                options.Metadata[CronRulesDigest.DigestMetadataKey] = _LocalDigest
            );
            services.AddSingleton<CronFleetAgreement>();
        };

    private static ServiceProvider _BuildServices(
        FakeTimeProvider time,
        IJobsHostScheduler? scheduler = null,
        Action<IServiceCollection>? configure = null
    )
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(time);
        services.AddSingleton<TimeProvider>(time);
        services.AddHeadlessGuidGenerator();
        services.AddSingleton(new SchedulerOptionsBuilder { NodeId = _NodeA });
        services.AddSingleton(scheduler ?? Substitute.For<IJobsHostScheduler>());
        configure?.Invoke(services);

        return services.BuildServiceProvider();
    }

    private static (
        InternalJobsManager<FakeTimeJob, FakeCronJob> Manager,
        JobsInMemoryPersistenceProvider<FakeTimeJob, FakeCronJob> Provider,
        FakeTimeProvider Time
    ) _Create(IJobsHostScheduler? scheduler = null, Action<IServiceCollection>? configure = null)
    {
        var time = new FakeTimeProvider(new DateTimeOffset(_Now, TimeSpan.Zero));
        var sp = _BuildServices(time, scheduler, configure);
        var provider = new JobsInMemoryPersistenceProvider<FakeTimeJob, FakeCronJob>(sp);

        return (_CreateManager(provider, time, sp), provider, time);
    }

    private static InternalJobsManager<FakeTimeJob, FakeCronJob> _CreateManager(
        IJobPersistenceProvider<FakeTimeJob, FakeCronJob> provider,
        FakeTimeProvider? time = null,
        IServiceProvider? sp = null
    )
    {
        time ??= new FakeTimeProvider(new DateTimeOffset(_Now, TimeSpan.Zero));
        sp ??= _BuildServices(time);

        return new InternalJobsManager<FakeTimeJob, FakeCronJob>(
            provider,
            time,
            Substitute.For<IJobsNotificationHubSender>(),
            new CronScheduleCache(TimeZoneInfo.Utc),
            NullLogger<InternalJobsManager<FakeTimeJob, FakeCronJob>>.Instance,
            JobsRequestSerializationOptions.Default,
            sp.GetRequiredService<IGuidGenerator>(),
            sp,
            sp.GetRequiredService<SchedulerOptionsBuilder>()
        );
    }

    private static CronDispatchCandidate _Candidate(FakeCronJob definition) =>
        new()
        {
            CronJobId = definition.Id,
            FunctionName = definition.Function,
            Expression = definition.Expression,
            TimeZoneId = definition.TimeZoneId,
            ScheduleRevision = definition.ScheduleRevision,
            ReconciledThroughUtc = definition.ReconciledThroughUtc,
            NextDueUtc = definition.NextDueUtc,
            Retries = definition.Retries,
            RetryIntervals = definition.RetryIntervals,
            OnNodeDeath = definition.OnNodeDeath,
            MissedRunGraceSeconds = definition.MissedRunGraceSeconds,
            OnMissedRun = definition.OnMissedRun,
            EvaluationFingerprint = definition.EvaluationFingerprint,
        };

    private static FakeCronJob _Definition(
        DateTime? nextDue = null,
        string? fingerprint = "stale",
        Guid? id = null,
        string? timeZoneId = null,
        string expression = "0 * * * * *",
        DateTime? reconciledThrough = null
    ) =>
        new()
        {
            Id = id ?? Guid.NewGuid(),
            Function = "cron-sweep",
            Expression = expression,
            TimeZoneId = timeZoneId,
            ScheduleRevision = 2,
            ReconciledThroughUtc = reconciledThrough ?? _Now.AddMinutes(-1),
            NextDueUtc = nextDue ?? _Now.AddDays(20),
            EvaluationFingerprint = fingerprint,
            CreatedAt = new DateTimeOffset(_Now.AddHours(-1), TimeSpan.Zero),
            UpdatedAt = new DateTimeOffset(_Now.AddMinutes(-1), TimeSpan.Zero),
        };
}
