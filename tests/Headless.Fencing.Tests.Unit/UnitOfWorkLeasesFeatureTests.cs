// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.ComponentModel;
using Headless.Fencing;
using Headless.Testing.Tests;
using Headless.UnitOfWork;

namespace Tests;

public sealed class UnitOfWorkLeasesFeatureTests : TestBase
{
    private static readonly FencedLease _Lease = new("t1", "job", "order-1", 7);
    private static readonly LeaseKey _Key = new("t1", "job", "order-1");

    [Fact]
    public async Task should_grant_on_the_unit_resource_with_the_resolved_key()
    {
        // given
        var context = new FencingTestContext();
        context.Tenant.Id = "t1";
        var (unit, _) = FencingTestContext.ActiveUnit();
        var expected = LeaseGrantResult.Granted(_Lease, DateTimeOffset.UnixEpoch);
        context
            .Store.GrantEnlistedAsync(
                unit,
                _Key,
                FencingTestContext.Duration,
                FencingTestContext.TakeoverOnly(LeaseTakeover.Allowed),
                AbortToken
            )
            .Returns(expected);

        // when
        var result = await context.Feature.GrantAsync(
            unit,
            "job",
            "order-1",
            FencingTestContext.Duration,
            new LeaseGrantOptions(),
            AbortToken
        );

        // then
        result.Should().BeSameAs(expected);
        await context.Store.DidNotReceiveWithAnyArgs().GrantAsync(default, default, default!, AbortToken);
    }

    [Fact]
    public async Task should_forward_renew_settle_release_and_fence_with_the_lease_key_and_generation()
    {
        // given
        var context = new FencingTestContext();
        var (unit, _) = FencingTestContext.ActiveUnit();
        context
            .Store.RenewEnlistedAsync(unit, _Key, 7, FencingTestContext.Duration, null, AbortToken)
            .Returns(new LeaseRenewalResult(LeaseRenewalStatus.Renewed, DateTimeOffset.UnixEpoch));
        context.Store.SettleEnlistedAsync(unit, _Key, 7, AbortToken).Returns(LeaseSettlementStatus.Settled);
        context.Store.ReleaseEnlistedAsync(unit, _Key, 7, AbortToken).Returns(LeaseSettlementStatus.Released);
        context.Store.FenceEnlistedAsync(unit, _Key, 7, AbortToken).Returns(LeaseFenceStatus.Current);

        // when
        var renewal = await context.Feature.RenewAsync(unit, _Lease, FencingTestContext.Duration, null, AbortToken);
        var settlement = await context.Feature.SettleAsync(unit, _Lease, AbortToken);
        var release = await context.Feature.ReleaseAsync(unit, _Lease, AbortToken);
        await context.Feature.FenceAsync(unit, _Lease, AbortToken);

        // then
        renewal.Status.Should().Be(LeaseRenewalStatus.Renewed);
        settlement.Should().Be(LeaseSettlementStatus.Settled);
        release.Should().Be(LeaseSettlementStatus.Released);
        await context.Store.Received(1).FenceEnlistedAsync(unit, _Key, 7, AbortToken);
    }

    [Fact]
    public async Task should_forward_the_renewal_progress_and_reject_an_oversized_one_before_enlisting()
    {
        // given
        var context = new FencingTestContext();
        var (unit, _) = FencingTestContext.ActiveUnit(isOwned: false);
        var progress = new LeaseProgress([4, 5], "exports.cursor/v1");
        var oversized = new LeaseProgress(new byte[FencingFieldLimits.ProgressMaxBytes + 1], "exports.cursor/v1");
        context
            .Store.RenewEnlistedAsync(unit, _Key, 7, FencingTestContext.Duration, progress, AbortToken)
            .Returns(new LeaseRenewalResult(LeaseRenewalStatus.Renewed, DateTimeOffset.UnixEpoch));

        // when
        var tooLarge = async () =>
            await context.Feature.RenewAsync(unit, _Lease, FencingTestContext.Duration, oversized, AbortToken);

        // then
        await tooLarge.Should().ThrowAsync<ArgumentException>().WithParameterName("progress");
        context.Store.ReceivedCalls().Should().BeEmpty();
        unit.DidNotReceive().PreventRetry(Arg.Any<string>());

        var renewal = await context.Feature.RenewAsync(unit, _Lease, FencingTestContext.Duration, progress, AbortToken);
        renewal.Status.Should().Be(LeaseRenewalStatus.Renewed);
    }

    [Theory]
    [InlineData(LeaseFenceStatus.Stale)]
    [InlineData(LeaseFenceStatus.Expired)]
    [InlineData(LeaseFenceStatus.Settled)]
    [InlineData(LeaseFenceStatus.Released)]
    [InlineData(LeaseFenceStatus.Abandoned)]
    public async Task should_throw_stale_lease_when_the_fence_is_not_current(LeaseFenceStatus status)
    {
        // given
        var context = new FencingTestContext();
        var (unit, _) = FencingTestContext.ActiveUnit();
        context.Store.FenceEnlistedAsync(unit, _Key, 7, AbortToken).Returns(status);

        // when
        var act = async () => await context.Feature.FenceAsync(unit, _Lease, AbortToken);

        // then
        var thrown = await act.Should().ThrowAsync<StaleLeaseException>();
        thrown.Which.Lease.Should().Be(_Lease);
        thrown.Which.Reason.Should().Be(status);
    }

    [Fact]
    public async Task should_leave_the_unit_shape_to_the_store_and_keep_a_resource_less_unit_replayable()
    {
        // given — what a unit must carry is the provider's to judge, so a resource-less unit reaches the store
        var context = new FencingTestContext();
        var unit = Substitute.For<IUnitOfWork>();
        unit.State.Returns(UnitOfWorkState.Active);
        unit.Resource.Returns((IUnitOfWorkResource?)null);

        // when
        await context.Feature.GrantAsync(
            unit,
            "job",
            "order-1",
            FencingTestContext.Duration,
            new LeaseGrantOptions(),
            AbortToken
        );
        await context.Feature.SettleAsync(unit, _Lease, AbortToken);

        // then — no execution strategy replays a resource-less unit, so nothing marks it
        context.Store.Received(2).ValidateEnlistment(unit);
        unit.DidNotReceive().PreventRetry(Arg.Any<string>());
    }

    [Fact]
    public async Task should_refuse_every_verb_the_store_cannot_host_before_any_command()
    {
        // given
        var context = new FencingTestContext();
        var (unit, _) = FencingTestContext.ActiveUnit(isOwned: false);
        context
            .Store.When(store => store.ValidateEnlistment(unit))
            .Do(_ => throw new InvalidOperationException("no relational resource"));

        // when
        Func<Task>[] calls =
        [
            async () =>
                await context.Feature.GrantAsync(
                    unit,
                    "job",
                    "order-1",
                    FencingTestContext.Duration,
                    new LeaseGrantOptions(),
                    AbortToken
                ),
            async () => await context.Feature.RenewAsync(unit, _Lease, FencingTestContext.Duration, null, AbortToken),
            async () => await context.Feature.SettleAsync(unit, _Lease, AbortToken),
            async () => await context.Feature.ReleaseAsync(unit, _Lease, AbortToken),
            async () => await context.Feature.FenceAsync(unit, _Lease, AbortToken),
        ];

        // then
        foreach (var call in calls)
        {
            await call.Should().ThrowAsync<InvalidOperationException>().WithMessage("no relational resource");
        }

        context
            .Store.ReceivedCalls()
            .Select(static c => c.GetMethodInfo().Name)
            .Should()
            .OnlyContain(static name => name == nameof(ILeaseStore.ValidateEnlistment));
        unit.DidNotReceive().PreventRetry(Arg.Any<string>());
    }

    [Theory]
    [InlineData(UnitOfWorkState.Completed)]
    [InlineData(UnitOfWorkState.Failed)]
    public async Task should_refuse_a_unit_that_is_not_active_before_the_store(UnitOfWorkState state)
    {
        // given
        var context = new FencingTestContext();
        var (unit, _) = FencingTestContext.ActiveUnit(isOwned: false);
        unit.State.Returns(state);

        // when
        var act = async () =>
            await context.Feature.GrantAsync(
                unit,
                "job",
                "order-1",
                FencingTestContext.Duration,
                new LeaseGrantOptions(),
                AbortToken
            );

        // then
        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage($"*{state}*fenced lease*");
        _AssertStoreUntouched(context);
        unit.DidNotReceive().PreventRetry(Arg.Any<string>());
    }

    [Fact]
    public async Task should_validate_arguments_before_the_unit()
    {
        // given — the unit is dead, but the invalid argument must be reported first
        var context = new FencingTestContext();
        var (unit, _) = FencingTestContext.ActiveUnit();
        unit.State.Returns(UnitOfWorkState.Completed);

        // when
        var act = async () =>
            await context.Feature.GrantAsync(
                unit,
                " job",
                "order-1",
                FencingTestContext.Duration,
                new LeaseGrantOptions(),
                AbortToken
            );

        // then
        await act.Should().ThrowAsync<ArgumentException>();
        _AssertStoreUntouched(context);
    }

    [Fact]
    public async Task should_reject_a_grant_duration_outside_the_bounds_before_the_store()
    {
        // given
        var context = new FencingTestContext();
        var (unit, _) = FencingTestContext.ActiveUnit(isOwned: false);

        // when
        var tooShort = async () =>
            await context.Feature.GrantAsync(
                unit,
                "job",
                "order-1",
                TimeSpan.FromMilliseconds(10),
                new LeaseGrantOptions(),
                AbortToken
            );
        var tooLong = async () =>
            await context.Feature.RenewAsync(unit, _Lease, TimeSpan.FromDays(2), null, AbortToken);

        // then
        await tooShort.Should().ThrowAsync<ArgumentOutOfRangeException>();
        await tooLong.Should().ThrowAsync<ArgumentOutOfRangeException>();
        _AssertStoreUntouched(context);
        unit.DidNotReceive().PreventRetry(Arg.Any<string>());
    }

    [Fact]
    public async Task should_refuse_a_null_unit()
    {
        var context = new FencingTestContext();

        var act = async () => await context.Feature.FenceAsync(null!, _Lease, AbortToken);

        await act.Should().ThrowAsync<ArgumentNullException>();
        _AssertStoreUntouched(context);
    }

    [Fact]
    public async Task should_not_prevent_retry_when_the_store_refuses_the_resource()
    {
        // given
        var context = new FencingTestContext();
        var (unit, _) = FencingTestContext.ActiveUnit(isOwned: false);
        context
            .Store.When(store => store.ValidateEnlistment(unit))
            .Do(_ => throw new InvalidOperationException("different database"));

        // when
        var act = async () =>
            await context.Feature.GrantAsync(
                unit,
                "job",
                "order-1",
                FencingTestContext.Duration,
                new LeaseGrantOptions(),
                AbortToken
            );

        // then
        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("different database");
        unit.DidNotReceive().PreventRetry(Arg.Any<string>());
        await context
            .Store.DidNotReceiveWithAnyArgs()
            .GrantEnlistedAsync(default!, default, default, default!, AbortToken);
    }

    [Fact]
    public async Task should_prevent_retry_once_on_an_observed_resource_between_validation_and_the_write()
    {
        // given
        var context = new FencingTestContext();
        var (unit, _) = FencingTestContext.ActiveUnit(isOwned: false);

        // when
        await context.Feature.GrantAsync(
            unit,
            "job",
            "order-1",
            FencingTestContext.Duration,
            new LeaseGrantOptions(),
            AbortToken
        );

        // then
        unit.Received(1).PreventRetry(Arg.Any<string>());
        Received.InOrder(() =>
        {
            context.Store.ValidateEnlistment(unit);
            unit.PreventRetry(Arg.Any<string>());
            _ = context.Store.GrantEnlistedAsync(
                unit,
                Arg.Any<LeaseKey>(),
                Arg.Any<TimeSpan>(),
                Arg.Any<LeaseGrantOptions>(),
                Arg.Any<CancellationToken>()
            );
        });
    }

    [Fact]
    public async Task should_prevent_retry_for_every_write_verb_on_an_observed_resource()
    {
        // given
        var context = new FencingTestContext();
        var (unit, _) = FencingTestContext.ActiveUnit(isOwned: false);

        // when
        await context.Feature.RenewAsync(unit, _Lease, FencingTestContext.Duration, null, AbortToken);
        await context.Feature.SettleAsync(unit, _Lease, AbortToken);
        await context.Feature.ReleaseAsync(unit, _Lease, AbortToken);

        // then
        unit.Received(3).PreventRetry(Arg.Any<string>());
    }

    [Fact]
    public async Task should_keep_an_owned_resource_replayable()
    {
        // given
        var context = new FencingTestContext();
        var (unit, _) = FencingTestContext.ActiveUnit(isOwned: true);

        // when
        await context.Feature.GrantAsync(
            unit,
            "job",
            "order-1",
            FencingTestContext.Duration,
            new LeaseGrantOptions(),
            AbortToken
        );
        await context.Feature.SettleAsync(unit, _Lease, AbortToken);

        // then
        unit.DidNotReceive().PreventRetry(Arg.Any<string>());
        context.Store.Received(2).ValidateEnlistment(unit);
    }

    [Fact]
    public async Task should_never_prevent_retry_for_a_fence_even_on_an_observed_resource()
    {
        // given — the fence only reads, so a replay re-runs it harmlessly
        var context = new FencingTestContext();
        var (unit, _) = FencingTestContext.ActiveUnit(isOwned: false);
        context.Store.FenceEnlistedAsync(unit, _Key, 7, AbortToken).Returns(LeaseFenceStatus.Current);

        // when
        await context.Feature.FenceAsync(unit, _Lease, AbortToken);

        // then
        unit.DidNotReceive().PreventRetry(Arg.Any<string>());
        context.Store.Received(1).ValidateEnlistment(unit);
    }

    [Fact]
    public async Task should_name_the_fenced_lease_operation_in_the_refusal()
    {
        var context = new FencingTestContext();
        var (unit, _) = FencingTestContext.ActiveUnit();
        unit.State.Returns(UnitOfWorkState.Completed);

        var act = async () => await context.Feature.FenceAsync(unit, _Lease, AbortToken);

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*fenced lease*");
    }

    private static void _AssertStoreUntouched(FencingTestContext context)
    {
        context.Store.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task should_claim_with_the_resolved_kind_and_warn_about_the_abandonment_only_once_the_unit_commits()
    {
        // given
        var context = new FencingTestContext();
        context.Options.TakeoverWarningThreshold = 1;
        var (unit, _) = FencingTestContext.ActiveUnit(isOwned: false);
        var claimed = new ExpiredLease(null, "job", "order-1", 7, DateTimeOffset.UnixEpoch, TakeoverCount: 2);
        context.Store.ClaimExpiredEnlistedAsync(unit, "job", null, AbortToken).Returns(claimed);
        Func<ValueTask>? onCompleted = null;
        unit.OnCompleted(Arg.Do<Func<ValueTask>>(work => onCompleted = work));

        // when
        var result = await context.Feature.ClaimExpiredAsync(unit, "job", after: null, AbortToken);

        // then
        result.Should().BeSameAs(claimed);
        unit.Received(1).PreventRetry(Arg.Any<string>());
        context.Logs.Entries.Should().BeEmpty("a claim the unit rolls back never abandoned the lease");

        onCompleted.Should().NotBeNull();
        await onCompleted!();
        context
            .Logs.Entries.Should()
            .ContainSingle()
            .Which.EventId.Name.Should()
            .Be("FencedLeaseAbandonThresholdReached");
    }

    [Fact]
    public async Task should_register_nothing_on_the_unit_when_no_expired_lease_is_left()
    {
        // given
        var context = new FencingTestContext();
        var (unit, _) = FencingTestContext.ActiveUnit();
        var after = new ExpiredLease("t1", "job", "order-1", 7, DateTimeOffset.UnixEpoch);
        context.Store.ClaimExpiredEnlistedAsync(unit, "job", after, AbortToken).Returns((ExpiredLease?)null);

        // when
        var result = await context.Feature.ClaimExpiredAsync(unit, "job", after, AbortToken);

        // then
        result.Should().BeNull();
        unit.DidNotReceiveWithAnyArgs().OnCompleted(default!);
    }

    [Fact]
    public async Task should_refuse_a_claim_the_store_cannot_host_before_any_command()
    {
        // given
        var context = new FencingTestContext();
        var (unit, _) = FencingTestContext.ActiveUnit();
        context.Store.When(store => store.ValidateEnlistment(unit)).Throw(new InvalidOperationException("no"));

        // when
        var claim = async () => await context.Feature.ClaimExpiredAsync(unit, "job", after: null, AbortToken);

        // then
        await claim.Should().ThrowAsync<InvalidOperationException>();
        await context
            .Store.DidNotReceiveWithAnyArgs()
            .ClaimExpiredEnlistedAsync(default!, default!, default, AbortToken);
    }

    [Fact]
    public async Task should_reject_an_undefined_takeover_choice_before_the_unit()
    {
        // given
        var context = new FencingTestContext();
        var (unit, _) = FencingTestContext.ActiveUnit();

        // when
        var grant = async () =>
            await context.Feature.GrantAsync(
                unit,
                "job",
                "order-1",
                FencingTestContext.Duration,
                new LeaseGrantOptions { Takeover = (LeaseTakeover)7 },
                AbortToken
            );

        // then
        await grant.Should().ThrowAsync<InvalidEnumArgumentException>();
        context.Store.DidNotReceiveWithAnyArgs().ValidateEnlistment(default!);
    }

    [Fact]
    public async Task should_hand_the_store_the_grant_options_as_passed_and_validate_them_before_the_unit()
    {
        // given
        var context = new FencingTestContext();
        context.Tenant.Id = "t1";
        var (unit, _) = FencingTestContext.ActiveUnit();
        var options = new LeaseGrantOptions { Holder = "cluster/node-1@3" };
        var expected = LeaseGrantResult.Held(3, DateTimeOffset.UnixEpoch);
        context
            .Store.GrantEnlistedAsync(unit, _Key, FencingTestContext.Duration, options, AbortToken)
            .Returns(expected);
        var oversized = new LeaseGrantOptions { Holder = new string('h', FencingFieldLimits.HolderMaxLength + 1) };

        // when
        var result = await context.Feature.GrantAsync(
            unit,
            "job",
            "order-1",
            FencingTestContext.Duration,
            options,
            AbortToken
        );
        var refused = async () =>
            await context.Feature.GrantAsync(
                unit,
                "job",
                "order-1",
                FencingTestContext.Duration,
                oversized,
                AbortToken
            );

        // then
        result.Should().BeSameAs(expected);
        await refused.Should().ThrowAsync<ArgumentException>().WithParameterName("options");
        context.Store.Received(1).ValidateEnlistment(unit);
    }
}
