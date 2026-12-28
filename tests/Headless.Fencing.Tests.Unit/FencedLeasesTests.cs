// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.ComponentModel;
using System.Data.Common;
using Headless.Fencing;
using Headless.Hosting;
using Headless.Testing.Tests;
using Headless.UnitOfWork;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Tests;

public sealed class FencedLeasesTests : TestBase
{
    private static readonly FencedLease _Lease = new(null, "job", "order-1", 7);
    private static readonly LeaseKey _Key = new("", "job", "order-1");

    [Fact]
    public async Task should_grant_autonomously_with_the_resolved_key()
    {
        // given
        var context = new FencingTestContext();
        context.Tenant.Id = "t1";
        var expected = LeaseGrantResult.Held(3, DateTimeOffset.UnixEpoch);
        context
            .Store.GrantAsync(
                new LeaseKey("t1", "job", "order-1"),
                FencingTestContext.Duration,
                FencingTestContext.TakeoverOnly(LeaseTakeover.Allowed),
                AbortToken
            )
            .Returns(expected);

        // when
        var result = await context.Leases.GrantAsync("job", "order-1", FencingTestContext.Duration, AbortToken);

        // then
        result.Should().BeSameAs(expected);
    }

    [Fact]
    public async Task should_hand_the_store_the_duration_truncated_to_microseconds()
    {
        // given
        var context = new FencingTestContext();
        var requested = FencingTestContext.Duration + TimeSpan.FromTicks(7);
        context
            .Store.GrantAsync(
                _Key,
                FencingTestContext.Duration,
                FencingTestContext.TakeoverOnly(LeaseTakeover.Allowed),
                AbortToken
            )
            .Returns(LeaseGrantResult.Held(3, DateTimeOffset.UnixEpoch));
        context
            .Store.RenewAsync(_Key, 7, FencingTestContext.Duration, null, AbortToken)
            .Returns(new LeaseRenewalResult(LeaseRenewalStatus.Stale, null));

        // when
        await context.Leases.GrantAsync("job", "order-1", requested, AbortToken);
        await context.Leases.RenewAsync(_Lease, requested, AbortToken);

        // then
        await context
            .Store.Received(1)
            .GrantAsync(
                _Key,
                FencingTestContext.Duration,
                FencingTestContext.TakeoverOnly(LeaseTakeover.Allowed),
                AbortToken
            );
        await context.Store.Received(1).RenewAsync(_Key, 7, FencingTestContext.Duration, null, AbortToken);
    }

    [Fact]
    public async Task should_forward_renew_settle_and_release_with_the_lease_key_and_generation()
    {
        // given
        var context = new FencingTestContext();
        context
            .Store.RenewAsync(_Key, 7, FencingTestContext.Duration, null, AbortToken)
            .Returns(new LeaseRenewalResult(LeaseRenewalStatus.Stale, null));
        context.Store.SettleAsync(_Key, 7, AbortToken).Returns(LeaseSettlementStatus.Expired);
        context.Store.ReleaseAsync(_Key, 7, AbortToken).Returns(LeaseSettlementStatus.Released);

        // when
        var renewal = await context.Leases.RenewAsync(_Lease, FencingTestContext.Duration, AbortToken);
        var settlement = await context.Leases.SettleAsync(_Lease, AbortToken);
        var release = await context.Leases.ReleaseAsync(_Lease, AbortToken);

        // then
        renewal.Status.Should().Be(LeaseRenewalStatus.Stale);
        settlement.Should().Be(LeaseSettlementStatus.Expired);
        release.Should().Be(LeaseSettlementStatus.Released);
    }

    [Fact]
    public async Task should_forward_the_renewal_progress_to_the_store()
    {
        // given
        var context = new FencingTestContext();
        var progress = new LeaseProgress([1, 2, 3], "exports.cursor/v1");
        context
            .Store.RenewAsync(_Key, 7, FencingTestContext.Duration, progress, AbortToken)
            .Returns(new LeaseRenewalResult(LeaseRenewalStatus.Renewed, DateTimeOffset.UnixEpoch));

        // when
        var renewal = await context.Leases.RenewAsync(_Lease, FencingTestContext.Duration, progress, AbortToken);

        // then
        renewal.Status.Should().Be(LeaseRenewalStatus.Renewed);
        await context.Store.Received(1).RenewAsync(_Key, 7, FencingTestContext.Duration, progress, AbortToken);
    }

    [Fact]
    public async Task should_reject_oversized_or_null_progress_before_the_store()
    {
        var context = new FencingTestContext();
        var oversized = new LeaseProgress(new byte[FencingFieldLimits.ProgressMaxBytes + 1], "exports.cursor/v1");

        var tooLarge = async () =>
            await context.Leases.RenewAsync(_Lease, FencingTestContext.Duration, oversized, AbortToken);
        var missing = async () =>
            await context.Leases.RenewAsync(_Lease, FencingTestContext.Duration, (LeaseProgress)null!, AbortToken);

        await tooLarge.Should().ThrowAsync<ArgumentException>().WithParameterName("progress");
        await missing.Should().ThrowAsync<ArgumentNullException>();
        context.Store.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task should_reject_a_duration_outside_the_bounds_before_the_store()
    {
        var context = new FencingTestContext();

        var grant = async () => await context.Leases.GrantAsync("job", "order-1", TimeSpan.Zero, AbortToken);
        var renew = async () => await context.Leases.RenewAsync(_Lease, TimeSpan.FromDays(3), AbortToken);

        await grant.Should().ThrowAsync<ArgumentOutOfRangeException>();
        await renew.Should().ThrowAsync<ArgumentOutOfRangeException>();
        context.Store.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task should_purge_by_kind_and_refuse_a_negative_age()
    {
        // given
        var context = new FencingTestContext();
        context.Store.PurgeBatchAsync("job", TimeSpan.FromHours(1), 500, AbortToken).Returns(4);

        // when
        var purged = await context.Leases.PurgeAsync("job", TimeSpan.FromHours(1), AbortToken);
        var negative = async () => await context.Leases.PurgeAsync("job", TimeSpan.FromSeconds(-1), AbortToken);

        // then
        purged.Should().Be(4);
        await negative.Should().ThrowAsync<ArgumentOutOfRangeException>();
    }

    [Fact]
    public async Task should_cap_purge_at_max_batches_per_run()
    {
        // given
        var context = new FencingTestContext();
        context.Options.Retention.BatchSize = 10;
        context.Options.Retention.MaxBatchesPerRun = 2;
        context.Store.PurgeBatchAsync("job", TimeSpan.FromHours(1), 10, AbortToken).Returns(10);

        // when
        var purged = await context.Leases.PurgeAsync("job", TimeSpan.FromHours(1), AbortToken);

        // then
        purged.Should().Be(20);
        await context.Store.Received(2).PurgeBatchAsync("job", TimeSpan.FromHours(1), 10, AbortToken);
    }

    [Fact]
    public async Task should_register_opt_in_fencing_retention_target_and_purge_configured_kinds()
    {
        // given: empty KindWindows -> target is disabled
        var store = Substitute.For<ILeaseStore>();
        var disabledServices = new ServiceCollection();
        disabledServices.AddLogging();
        disabledServices.AddHeadlessFencing(setup => setup.RegisterExtension(new StubFencingExtension(store)));
        await using (var disabledProvider = disabledServices.BuildServiceProvider())
        {
            var targets = await disabledProvider.GetRequiredService<IRetentionRunner>().ListTargetsAsync(AbortToken);
            targets
                .Should()
                .ContainSingle(static t =>
                    string.Equals(t.Name, "fencing.leases", StringComparison.Ordinal) && !t.IsEnabled
                );
        }

        // given: configured KindWindows -> enabled and drains across all kinds
        store.PurgeBatchAsync("imports", TimeSpan.FromDays(7), 25, Arg.Any<CancellationToken>()).Returns(3);
        store.PurgeBatchAsync("jobs", TimeSpan.FromDays(1), 25, Arg.Any<CancellationToken>()).Returns(5);

        var enabledServices = new ServiceCollection();
        enabledServices.AddLogging();
        enabledServices.AddHeadlessFencing(setup =>
        {
            setup.RegisterExtension(new StubFencingExtension(store));
            setup.ConfigureOptions(o =>
            {
                o.Retention.BatchSize = 25;
                o.Retention.MaxBatchesPerRun = 4;
                o.Retention.KindWindows["imports"] = TimeSpan.FromDays(7);
                o.Retention.KindWindows["jobs"] = TimeSpan.FromDays(1);
            });
        });

        await using var enabledProvider = enabledServices.BuildServiceProvider(
            new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true }
        );
        var runner = enabledProvider.GetRequiredService<IRetentionRunner>();

        // when
        var summary = await runner.RunAllAsync(AbortToken);

        // then
        summary.HasFailures.Should().BeFalse();
        summary.TotalDeletedCount.Should().Be(8);
        summary.Outcomes.Should().ContainSingle().Which.Name.Should().Be("fencing.leases");
    }

    private sealed class StubFencingExtension(ILeaseStore store) : IFencingProviderOptionsExtension
    {
        public void AddServices(IServiceCollection services) => services.AddSingleton(store);
    }

    [Fact]
    public async Task should_hand_each_claimed_lease_to_the_handler_in_its_own_committed_unit()
    {
        // given
        var context = new FencingTestContext();
        var first = _Expired("a", 1);
        var second = _Expired("b", 2);
        var units = _QueueUnits(context, 3);
        _QueueClaims(context, first, second, null);
        var seen = new List<(ExpiredLease Lease, IUnitOfWork Unit)>();

        // when
        var result = await context.Leases.SweepExpiredAsync(
            "job",
            (lease, unit, _) =>
            {
                seen.Add((lease, unit));
                return ValueTask.CompletedTask;
            },
            limit: 10,
            AbortToken
        );

        // then
        result.Handled.Should().Equal(first, second);
        result.Failures.Should().BeEmpty();
        seen.Should().Equal((first, units[0].Unit), (second, units[1].Unit));
        await units[0].Unit.Received(1).CompleteAsync(CancellationToken.None);
        await units[1].Unit.Received(1).CompleteAsync(CancellationToken.None);
        await units[2].Unit.DidNotReceiveWithAnyArgs().CompleteAsync(AbortToken);
        await units[2].Unit.Received(1).RollbackAsync();
    }

    [Fact]
    public async Task should_advance_the_cursor_past_every_visited_lease()
    {
        // given
        var context = new FencingTestContext();
        var first = _Expired("a", 1);
        var second = _Expired("b", 2);
        var units = _QueueUnits(context, 3);
        _QueueClaims(context, first, second, null);

        // when
        await context.Leases.SweepExpiredAsync(
            "job",
            (lease, _, _) => lease == first ? throw new InvalidOperationException("boom") : ValueTask.CompletedTask,
            limit: 10,
            AbortToken
        );

        // then — a failed lease still moves the cursor, so this call never re-claims it
        Received.InOrder(() =>
        {
            _ = context.Store.ClaimExpiredEnlistedAsync(units[0].Unit, "job", null, AbortToken);
            _ = context.Store.ClaimExpiredEnlistedAsync(units[1].Unit, "job", first, AbortToken);
            _ = context.Store.ClaimExpiredEnlistedAsync(units[2].Unit, "job", second, AbortToken);
        });
    }

    [Fact]
    public async Task should_roll_back_only_the_lease_whose_handler_threw_and_report_it()
    {
        // given
        var context = new FencingTestContext();
        var first = _Expired("a", 1);
        var second = _Expired("b", 2);
        var units = _QueueUnits(context, 3);
        _QueueClaims(context, first, second, null);
        var failure = new InvalidOperationException("boom");

        // when
        var result = await context.Leases.SweepExpiredAsync(
            "job",
            (lease, _, _) => lease == first ? throw failure : ValueTask.CompletedTask,
            limit: 10,
            AbortToken
        );

        // then
        result.Handled.Should().Equal(second);
        result.Failures.Should().ContainSingle().Which.Should().Be(new LeaseSweepFailure(first, failure));
        await units[0].Unit.DidNotReceiveWithAnyArgs().CompleteAsync(AbortToken);
        await units[0].Unit.Received(1).RollbackAsync();
        await units[1].Unit.Received(1).CompleteAsync(CancellationToken.None);
    }

    [Fact]
    public async Task should_stop_at_the_limit_without_claiming_more()
    {
        // given
        var context = new FencingTestContext();
        var units = _QueueUnits(context, 3);
        _QueueClaims(context, _Expired("a", 1), _Expired("b", 2), _Expired("c", 3));

        // when
        var result = await context.Leases.SweepExpiredAsync(
            "job",
            static (_, _, _) => ValueTask.CompletedTask,
            limit: 2,
            AbortToken
        );

        // then
        result.Handled.Should().HaveCount(2);
        await context.Store.Received(2).BeginOwnedUnitAsync(AbortToken);
        units[2].Unit.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task should_propagate_the_callers_cancellation_from_a_handler()
    {
        // given
        var context = new FencingTestContext();
        var units = _QueueUnits(context, 1);
        _QueueClaims(context, _Expired("a", 1));
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(AbortToken);

        // when
        var act = async () =>
            await context.Leases.SweepExpiredAsync(
                "job",
                async (_, _, token) =>
                {
                    await cts.CancelAsync();
                    token.ThrowIfCancellationRequested();
                },
                limit: 5,
                cts.Token
            );

        // then
        await act.Should().ThrowAsync<OperationCanceledException>();
        await units[0].Unit.DidNotReceiveWithAnyArgs().CompleteAsync(AbortToken);
    }

    [Fact]
    public async Task should_warn_about_a_committed_abandonment_at_the_takeover_threshold_only()
    {
        // given
        var context = new FencingTestContext();
        context.Options.TakeoverWarningThreshold = 2;
        var below = _Expired("a", 1) with { TakeoverCount = 1 };
        var atThreshold = _Expired("b", 2) with { TakeoverCount = 2 };
        var failing = _Expired("c", 3) with { TakeoverCount = 5 };
        _QueueUnits(context, 4);
        _QueueClaims(context, below, atThreshold, failing, null);

        // when
        await context.Leases.SweepExpiredAsync(
            "job",
            (lease, _, _) => lease == failing ? throw new InvalidOperationException("boom") : ValueTask.CompletedTask,
            limit: 10,
            AbortToken
        );

        // then — a claim its handler rolled back never counted, so it is not reported
        var entry = context.Logs.Entries.Should().ContainSingle().Subject;
        entry.Level.Should().Be(LogLevel.Warning);
        entry.EventId.Name.Should().Be("FencedLeaseAbandonThresholdReached");
        entry.Message.Should().Contain("job/b").And.Contain(" 2 ");
    }

    [Fact]
    public async Task should_report_the_lease_as_handled_and_alert_when_a_post_commit_callback_throws()
    {
        // given — CompleteAsync commits (unit.State becomes Completed) and then surfaces an OnCompleted fault
        var context = new FencingTestContext();
        context.Options.TakeoverWarningThreshold = 1;
        var first = _Expired("a", 1) with { TakeoverCount = 1 };
        var second = _Expired("b", 2) with { TakeoverCount = 1 };
        var units = _QueueUnits(context, 3);
        _QueueClaims(context, first, second, null);

        var firstState = UnitOfWorkState.Active;
        units[0].Unit.State.Returns(_ => firstState);
        units[0]
            .Unit.CompleteAsync(CancellationToken.None)
            .Returns(_ =>
            {
                firstState = UnitOfWorkState.Completed;

                return ValueTask.FromException(new InvalidOperationException("post-commit callback fault"));
            });

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(AbortToken);
        var secondState = UnitOfWorkState.Active;
        units[1].Unit.State.Returns(_ => secondState);
        units[1]
            .Unit.CompleteAsync(CancellationToken.None)
            .Returns(_ =>
            {
                secondState = UnitOfWorkState.Completed;

                return ValueTask.FromException(
                    new OperationCanceledException("post-commit callback cancelled", cts.Token)
                );
            });

        // when
        var result = await context.Leases.SweepExpiredAsync(
            "job",
            async (lease, _, _) =>
            {
                if (lease == second)
                {
                    await cts.CancelAsync();
                }
            },
            limit: 2,
            cts.Token
        );

        // then — both claims committed, so both are Handled, alerted, logged as warnings, and never rolled back
        result.Handled.Should().Equal(first, second);
        result.Failures.Should().BeEmpty();
        await units[0].Unit.DidNotReceive().RollbackAsync();
        await units[1].Unit.DidNotReceive().RollbackAsync();
        context
            .Logs.Entries.Where(static e =>
                string.Equals(e.EventId.Name, "FencedLeaseAbandonThresholdReached", StringComparison.Ordinal)
            )
            .Should()
            .HaveCount(2);
        var drainWarnings = context
            .Logs.Entries.Where(static e =>
                string.Equals(e.EventId.Name, "FencedLeaseSweepPostCommitDrainFaulted", StringComparison.Ordinal)
            )
            .ToList();
        drainWarnings.Should().HaveCount(2);
        drainWarnings.Should().AllSatisfy(static e => e.Level.Should().Be(LogLevel.Warning));
    }

    [Fact]
    public async Task should_report_the_lease_as_failed_and_roll_back_when_commit_fails_before_completion()
    {
        // given — CompleteAsync throws while unit.State is Failed (transaction never committed)
        var context = new FencingTestContext();
        context.Options.TakeoverWarningThreshold = 1;
        var lease = _Expired("a", 1) with { TakeoverCount = 1 };
        var units = _QueueUnits(context, 2);
        _QueueClaims(context, lease, null);

        var state = UnitOfWorkState.Active;
        units[0].Unit.State.Returns(_ => state);
        units[0]
            .Unit.CompleteAsync(CancellationToken.None)
            .Returns(_ =>
            {
                state = UnitOfWorkState.Failed;

                return ValueTask.FromException(new InvalidOperationException("commit failed"));
            });

        // when
        var result = await context.Leases.SweepExpiredAsync("job", (_, _, _) => ValueTask.CompletedTask, 2, AbortToken);

        // then — uncommitted failure lands in Failures, rolls back, and emits neither alert nor post-commit warning
        result.Handled.Should().BeEmpty();
        result.Failures.Should().ContainSingle().Which.Lease.Should().Be(lease);
        await units[0].Unit.Received(1).RollbackAsync();
        context.Logs.Entries.Should().BeEmpty();
    }

    [Fact]
    public async Task should_validate_sweep_arguments_before_the_store()
    {
        var context = new FencingTestContext();

        var badLimit = async () =>
            await context.Leases.SweepExpiredAsync("job", static (_, _, _) => ValueTask.CompletedTask, 0, AbortToken);
        var badKind = async () =>
            await context.Leases.SweepExpiredAsync(" job", static (_, _, _) => ValueTask.CompletedTask, 1, AbortToken);
        var noHandler = async () => await context.Leases.SweepExpiredAsync("job", null!, 1, AbortToken);

        await badLimit.Should().ThrowAsync<ArgumentOutOfRangeException>();
        await badKind.Should().ThrowAsync<ArgumentException>();
        await noHandler.Should().ThrowAsync<ArgumentNullException>();
        context.Store.ReceivedCalls().Should().BeEmpty();
    }

    private static ExpiredLease _Expired(string resource, long generation)
    {
        return new ExpiredLease(null, "job", resource, generation, DateTimeOffset.UnixEpoch.AddSeconds(generation));
    }

    private List<(IUnitOfWork Unit, IRelationalUnitOfWorkResource Resource)> _QueueUnits(
        FencingTestContext context,
        int count
    )
    {
        var units = Enumerable.Range(0, count).Select(_ => FencingTestContext.ActiveUnit(isOwned: true)).ToList();
        var queue = new Queue<IUnitOfWork>(units.Select(static u => u.Unit));
        context
            .Store.BeginOwnedUnitAsync(Arg.Any<CancellationToken>())
            .Returns(_ => ValueTask.FromResult(queue.Dequeue()));

        return units;
    }

    private void _QueueClaims(FencingTestContext context, params ExpiredLease?[] claims)
    {
        var queue = new Queue<ExpiredLease?>(claims);
        context
            .Store.ClaimExpiredEnlistedAsync(
                Arg.Any<IUnitOfWork>(),
                "job",
                Arg.Any<ExpiredLease?>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(_ => ValueTask.FromResult(queue.Dequeue()));
    }

    [Fact]
    public async Task should_hand_the_store_the_takeover_choice()
    {
        // given
        var context = new FencingTestContext();
        context.Tenant.Id = "t1";
        var expected = LeaseGrantResult.Expired(3, DateTimeOffset.UnixEpoch);
        context
            .Store.GrantAsync(
                new LeaseKey("t1", "job", "order-1"),
                FencingTestContext.Duration,
                FencingTestContext.TakeoverOnly(LeaseTakeover.AfterSweep),
                AbortToken
            )
            .Returns(expected);

        // when
        var result = await context.Leases.GrantAsync(
            "job",
            "order-1",
            FencingTestContext.Duration,
            LeaseTakeover.AfterSweep,
            AbortToken
        );

        // then
        result.Should().BeSameAs(expected);
    }

    [Fact]
    public async Task should_reject_an_undefined_takeover_choice_before_the_store()
    {
        // given
        var context = new FencingTestContext();

        // when
        var grant = async () =>
            await context.Leases.GrantAsync(
                "job",
                "order-1",
                FencingTestContext.Duration,
                (LeaseTakeover)7,
                AbortToken
            );

        // then
        await grant.Should().ThrowAsync<InvalidEnumArgumentException>();
        await context.Store.DidNotReceiveWithAnyArgs().GrantAsync(default, default, default!, AbortToken);
    }

    [Fact]
    public async Task should_read_the_status_with_the_lease_key_and_generation()
    {
        // given
        var context = new FencingTestContext();
        var lease = new FencedLease("t1", "job", "order-1", 7);
        context
            .Store.GetStatusAsync(new LeaseKey("t1", "job", "order-1"), 7, AbortToken)
            .Returns(LeaseFenceStatus.Expired);

        // when
        var status = await context.Leases.GetStatusAsync(lease, AbortToken);

        // then
        status.Should().Be(LeaseFenceStatus.Expired);
    }

    [Fact]
    public async Task should_forward_a_status_read_on_the_callers_connection_and_transaction()
    {
        // given
        var context = new FencingTestContext();
        var connection = Substitute.For<DbConnection>();
        var transaction = Substitute.For<DbTransaction>();
        context.Store.GetStatusAsync(_Key, 7, connection, transaction, AbortToken).Returns(LeaseFenceStatus.Settled);

        // when
        var status = await context.Leases.GetStatusAsync(_Lease, connection, transaction, AbortToken);

        // then
        status.Should().Be(LeaseFenceStatus.Settled);
    }

    [Fact]
    public async Task should_refuse_a_null_connection_before_the_store()
    {
        // given
        var context = new FencingTestContext();

        // when
        var act = async () =>
            await context.Leases.GetStatusAsync(_Lease, connection: null!, cancellationToken: AbortToken);

        // then
        await act.Should().ThrowAsync<ArgumentNullException>().WithParameterName("connection");
        context.Store.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task should_hand_the_store_the_grant_options_as_passed()
    {
        // given
        var context = new FencingTestContext();
        var options = new LeaseGrantOptions { Takeover = LeaseTakeover.AfterSweep, Holder = "cluster/node-1@3" };
        var expected = LeaseGrantResult.Granted(_Lease, DateTimeOffset.UnixEpoch);
        context.Store.GrantAsync(_Key, FencingTestContext.Duration, options, AbortToken).Returns(expected);

        // when
        var result = await context.Leases.GrantAsync(
            "job",
            "order-1",
            FencingTestContext.Duration,
            options,
            AbortToken
        );

        // then
        result.Should().BeSameAs(expected);
    }

    [Fact]
    public async Task should_reject_null_oversized_blank_or_unportable_grant_options_before_the_store()
    {
        // given
        var context = new FencingTestContext();
        var longHolder = new LeaseGrantOptions { Holder = new string('h', FencingFieldLimits.HolderMaxLength + 1) };
        var blankHolder = new LeaseGrantOptions { Holder = "  " };
        var nulHolder = new LeaseGrantOptions { Holder = "node\0a" };
        var loneSurrogateHolder = new LeaseGrantOptions { Holder = "node-\uD800" };

        Func<Task> grant(LeaseGrantOptions options) =>
            async () =>
                await context.Leases.GrantAsync("job", "order-1", FencingTestContext.Duration, options, AbortToken);

        // when / then
        await grant(null!).Should().ThrowAsync<ArgumentNullException>();
        await grant(longHolder).Should().ThrowAsync<ArgumentException>().WithParameterName("options");
        await grant(blankHolder).Should().ThrowAsync<ArgumentException>().WithParameterName("options");
        await grant(nulHolder).Should().ThrowAsync<ArgumentException>().WithParameterName("options");
        await grant(loneSurrogateHolder).Should().ThrowAsync<ArgumentException>().WithParameterName("options");
        context.Store.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task should_accept_a_holder_at_its_limit()
    {
        // given
        var context = new FencingTestContext();
        var options = new LeaseGrantOptions { Holder = new string('h', FencingFieldLimits.HolderMaxLength) };
        context
            .Store.GrantAsync(_Key, FencingTestContext.Duration, options, AbortToken)
            .Returns(LeaseGrantResult.Held(3, DateTimeOffset.UnixEpoch));

        // when
        var result = await context.Leases.GrantAsync(
            "job",
            "order-1",
            FencingTestContext.Duration,
            options,
            AbortToken
        );

        // then
        result.Status.Should().Be(LeaseGrantStatus.Held);
    }

    [Fact]
    public async Task should_read_and_revoke_the_current_attempt_by_the_resolved_key()
    {
        // given
        var context = new FencingTestContext();
        context.Tenant.Id = "t1";
        var key = new LeaseKey("t1", "job", "order-1");
        var lease = new FencedLease("t1", "job", "order-1", 7);
        var snapshot = new LeaseSnapshot
        {
            Lease = lease,
            Status = LeaseFenceStatus.Current,
            ExpiresAt = DateTimeOffset.UnixEpoch,
            Holder = "cluster/node-1@3",
            TakeoverCount = 0,
            GrantedAt = DateTimeOffset.UnixEpoch,
            EndedAt = null,
            ProgressSizeBytes = null,
            ProgressContract = null,
        };
        var connection = Substitute.For<DbConnection>();
        var transaction = Substitute.For<DbTransaction>();
        context.Store.GetCurrentAsync(key, AbortToken).Returns(snapshot);
        context.Store.GetCurrentAsync(key, connection, transaction, AbortToken).Returns(snapshot);
        context.Store.RevokeAsync(key, AbortToken).Returns(lease);

        // when
        var current = await context.Leases.GetCurrentAsync("job", "order-1", AbortToken);
        var onConnection = await context.Leases.GetCurrentAsync("job", "order-1", connection, transaction, AbortToken);
        var revoked = await context.Leases.RevokeAsync("job", "order-1", AbortToken);

        // then
        current.Should().BeSameAs(snapshot);
        current!.IsLive.Should().BeTrue();
        onConnection.Should().BeSameAs(snapshot);
        revoked.Should().Be(lease);
    }

    [Fact]
    public async Task should_refuse_a_null_connection_for_the_current_read_before_the_store()
    {
        // given
        var context = new FencingTestContext();

        // when
        var act = async () =>
            await context.Leases.GetCurrentAsync("job", "order-1", connection: null!, cancellationToken: AbortToken);

        // then
        await act.Should().ThrowAsync<ArgumentNullException>().WithParameterName("connection");
        context.Store.ReceivedCalls().Should().BeEmpty();
    }

    [Theory]
    [InlineData(" exports")]
    [InlineData("exports ")]
    [InlineData("exp\0orts")]
    [InlineData("")]
    public void should_reject_non_portable_kind_windows_keys_in_retention_validator(string invalidKind)
    {
        var validator = new FencingRetentionOptionsValidator();
        var options = new FencingRetentionOptions();
        options.KindWindows[invalidKind] = TimeSpan.FromDays(7);

        validator.Validate(options).IsValid.Should().BeFalse();
    }

    [Fact]
    public async Task should_round_robin_fencing_retention_kinds_so_a_busy_kind_does_not_starve_later_kinds()
    {
        // given — "alpha" keeps returning full batches, "zeta" has 1 batch; budget = 2 batches total
        var context = new FencingTestContext();
        context.Options.Retention.BatchSize = 2;
        context.Options.Retention.MaxBatchesPerRun = 2;
        context.Options.Retention.KindWindows["alpha"] = TimeSpan.FromDays(7);
        context.Options.Retention.KindWindows["zeta"] = TimeSpan.FromDays(7);

        context.Store.PurgeBatchAsync("alpha", TimeSpan.FromDays(7), 2, AbortToken).Returns(2);
        context.Store.PurgeBatchAsync("zeta", TimeSpan.FromDays(7), 2, AbortToken).Returns(1);

        var monitor = Substitute.For<Microsoft.Extensions.Options.IOptionsMonitor<FencingOptions>>();
        monitor.CurrentValue.Returns(context.Options);
        var target = new FencingRetentionTarget(context.Store, monitor, TimeProvider.System);

        // when
        var result = await target.RunAsync(AbortToken);

        // then — both kinds received a batch in round 1 before the 2-batch budget stopped the pass
        result.DeletedCount.Should().Be(3);
        result.BatchesExecuted.Should().Be(2);
        result.HasMore.Should().BeTrue();
        await context.Store.Received(1).PurgeBatchAsync("alpha", TimeSpan.FromDays(7), 2, AbortToken);
        await context.Store.Received(1).PurgeBatchAsync("zeta", TimeSpan.FromDays(7), 2, AbortToken);
    }

    [Fact]
    public async Task should_rotate_starting_kind_across_passes_when_kinds_exceed_max_batches_per_run()
    {
        // given — 3 busy kinds under MaxBatchesPerRun = 2: without cross-pass rotation, "gamma" would never run
        var context = new FencingTestContext();
        context.Options.Retention.BatchSize = 2;
        context.Options.Retention.MaxBatchesPerRun = 2;
        context.Options.Retention.KindWindows["alpha"] = TimeSpan.FromDays(7);
        context.Options.Retention.KindWindows["beta"] = TimeSpan.FromDays(7);
        context.Options.Retention.KindWindows["gamma"] = TimeSpan.FromDays(7);

        context.Store.PurgeBatchAsync(Arg.Any<string>(), TimeSpan.FromDays(7), 2, AbortToken).Returns(2);

        var monitor = Substitute.For<Microsoft.Extensions.Options.IOptionsMonitor<FencingOptions>>();
        monitor.CurrentValue.Returns(context.Options);
        var cursor = new FencingRetentionCursor();

        // when — two consecutive transient target passes run
        var pass1 = await new FencingRetentionTarget(context.Store, monitor, TimeProvider.System, cursor).RunAsync(
            AbortToken
        );
        var pass2 = await new FencingRetentionTarget(context.Store, monitor, TimeProvider.System, cursor).RunAsync(
            AbortToken
        );

        // then — pass 1 starts at alpha (hits alpha, beta); pass 2 rotates to beta (hits beta, gamma)
        pass1.HasMore.Should().BeTrue();
        pass2.HasMore.Should().BeTrue();
        await context.Store.Received(1).PurgeBatchAsync("alpha", TimeSpan.FromDays(7), 2, AbortToken);
        await context.Store.Received(2).PurgeBatchAsync("beta", TimeSpan.FromDays(7), 2, AbortToken);
        await context.Store.Received(1).PurgeBatchAsync("gamma", TimeSpan.FromDays(7), 2, AbortToken);
    }
}
