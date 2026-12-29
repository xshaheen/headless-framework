// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Sequences;
using Headless.Testing.Tests;
using Headless.UnitOfWork;

namespace Tests;

public sealed class SequenceAdvanceTests : TestBase
{
    [Theory]
    [InlineData(null, 1L, SequenceAdvanceStatus.Next, null)]
    [InlineData(null, 4L, SequenceAdvanceStatus.Skipped, null)]
    [InlineData(null, 0L, SequenceAdvanceStatus.Stale, null)]
    [InlineData(7L, 8L, SequenceAdvanceStatus.Next, 7L)]
    [InlineData(7L, 10L, SequenceAdvanceStatus.Skipped, 7L)]
    [InlineData(7L, 7L, SequenceAdvanceStatus.Stale, 7L)]
    [InlineData(7L, 3L, SequenceAdvanceStatus.Stale, 7L)]
    public async Task should_classify_a_reported_value_against_the_value_stored_before(
        long? stored,
        long reported,
        SequenceAdvanceStatus expected,
        long? previous
    )
    {
        // given
        var context = _Reported(out var unit);
        context
            .Store.AdvanceEnlistedAsync(unit, new SequenceKey("", "pos", "terminal-1"), reported, 0, AbortToken)
            .Returns(stored);

        // when
        var advance = await context.Feature.AdvanceToAsync(unit, "pos", reported, "terminal-1", AbortToken);

        // then
        advance.Should().Be(new SequenceAdvance(expected, previous));
        advance.IsAccepted.Should().Be(expected != SequenceAdvanceStatus.Stale);
    }

    [Fact]
    public async Task should_create_the_counter_one_step_below_the_policy_start()
    {
        // given
        var context = new SequenceTestContext();
        context.Options.Policies["pos"] = new SequencePolicy
        {
            Mode = SequenceMode.Reported,
            Start = 100,
            Step = 5,
        };
        var (unit, _) = SequenceTestContext.ActiveUnit();
        context.Store.AdvanceEnlistedAsync(unit, Arg.Any<SequenceKey>(), 100, 95, AbortToken).Returns((long?)null);

        // when
        var advance = await context.Feature.AdvanceToAsync(unit, "pos", 100, cancellationToken: AbortToken);

        // then
        advance.Should().Be(new SequenceAdvance(SequenceAdvanceStatus.Next, Previous: null));
    }

    [Fact]
    public async Task should_preserve_previous_when_stored_value_equals_current_baseline()
    {
        // given: counter already accepted 95 before Start/Step were raised to baseline 95
        var context = new SequenceTestContext();
        context.Options.Policies["pos"] = new SequencePolicy
        {
            Mode = SequenceMode.Reported,
            Start = 100,
            Step = 5,
        };
        var (unit, _) = SequenceTestContext.ActiveUnit();
        context.Store.AdvanceEnlistedAsync(unit, Arg.Any<SequenceKey>(), 100, 95, AbortToken).Returns(95L);

        // when
        var advance = await context.Feature.AdvanceToAsync(unit, "pos", 100, cancellationToken: AbortToken);

        // then
        advance.Should().Be(new SequenceAdvance(SequenceAdvanceStatus.Next, Previous: 95L));
    }

    [Fact]
    public async Task should_classify_an_advance_above_stored_value_when_reported_value_is_at_or_below_raised_baseline()
    {
        // given: counter holds 90 from an earlier policy; Start was raised to 100 (baseline 95) and 95 is reported
        var context = new SequenceTestContext();
        context.Options.Policies["pos"] = new SequencePolicy
        {
            Mode = SequenceMode.Reported,
            Start = 100,
            Step = 5,
        };
        var (unit, _) = SequenceTestContext.ActiveUnit();
        context.Store.AdvanceEnlistedAsync(unit, Arg.Any<SequenceKey>(), 95, 95, AbortToken).Returns(90L);

        // when
        var advance = await context.Feature.AdvanceToAsync(unit, "pos", 95, cancellationToken: AbortToken);

        // then
        advance.Should().Be(new SequenceAdvance(SequenceAdvanceStatus.Next, Previous: 90L));
    }

    [Fact]
    public async Task should_refuse_a_counter_not_registered_as_reported_before_the_store()
    {
        // given
        var context = new SequenceTestContext().GapFree("receipt");
        var (unit, _) = SequenceTestContext.ActiveUnit();

        // when
        var act = async () => await context.Feature.AdvanceToAsync(unit, "receipt", 1, cancellationToken: AbortToken);

        // then
        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*SequenceMode.Reported*");
        context.Store.ReceivedCalls().Should().BeEmpty();
        unit.DidNotReceive().PreventRetry(Arg.Any<string>());
    }

    [Fact]
    public async Task should_refuse_a_reported_counter_on_every_issuing_entry_point()
    {
        // given
        var context = _Reported(out var unit);

        // when
        var next = async () => await context.Feature.NextAsync(unit, "pos", cancellationToken: AbortToken);
        var number = async () => await context.Feature.NextNumberAsync(unit, "pos", AbortToken);
        var fast = async () => await context.Generator.NextAsync("pos", cancellationToken: AbortToken);

        // then
        await next.Should().ThrowAsync<InvalidOperationException>().WithMessage("*AdvanceToAsync*");
        await number.Should().ThrowAsync<InvalidOperationException>().WithMessage("*AdvanceToAsync*");
        await fast.Should().ThrowAsync<InvalidOperationException>().WithMessage("*AdvanceToAsync*");
        context.Store.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task should_mark_an_observed_unit_non_retryable_after_the_checks()
    {
        // given
        var context = new SequenceTestContext();
        context.Options.Policies["pos"] = new SequencePolicy { Mode = SequenceMode.Reported };
        var (unit, _) = SequenceTestContext.ActiveUnit(isOwned: false);

        // when
        await context.Feature.AdvanceToAsync(unit, "pos", 1, cancellationToken: AbortToken);

        // then
        unit.Received(1).PreventRetry(Arg.Any<string>());
    }

    [Theory]
    [InlineData(long.MaxValue - 5, long.MaxValue, 10L, SequenceAdvanceStatus.Skipped)]
    [InlineData(long.MaxValue - 1, long.MaxValue, 2L, SequenceAdvanceStatus.Skipped)]
    [InlineData(long.MaxValue - 5, long.MaxValue, 5L, SequenceAdvanceStatus.Next)]
    public async Task should_classify_an_advance_near_int64_max_without_overflowing(
        long stored,
        long reported,
        long step,
        SequenceAdvanceStatus expected
    )
    {
        // given
        var context = new SequenceTestContext();
        context.Options.Policies["pos"] = new SequencePolicy
        {
            Mode = SequenceMode.Reported,
            Start = step,
            Step = step,
        };
        var (unit, _) = SequenceTestContext.ActiveUnit();
        context
            .Store.AdvanceEnlistedAsync(unit, Arg.Any<SequenceKey>(), reported, 0, AbortToken)
            .Returns((long?)stored);

        // when
        var advance = await context.Feature.AdvanceToAsync(unit, "pos", reported, cancellationToken: AbortToken);

        // then
        advance.Should().Be(new SequenceAdvance(expected, stored));
    }

    [Fact]
    public async Task should_throw_before_preventing_retry_when_reported_baseline_underflows()
    {
        // given
        var context = new SequenceTestContext();
        context.Options.Policies["pos"] = new SequencePolicy
        {
            Mode = SequenceMode.Reported,
            Start = long.MinValue,
            Step = 1,
        };
        var (unit, _) = SequenceTestContext.ActiveUnit(isOwned: false);

        // when
        var act = async () => await context.Feature.AdvanceToAsync(unit, "pos", 1, cancellationToken: AbortToken);

        // then
        await act.Should().ThrowAsync<OverflowException>();
        unit.DidNotReceive().PreventRetry(Arg.Any<string>());
        context.Store.ReceivedCalls().Should().BeEmpty();
    }

    private static SequenceTestContext _Reported(out IUnitOfWork unit)
    {
        var context = new SequenceTestContext();
        context.Options.Policies["pos"] = new SequencePolicy { Mode = SequenceMode.Reported };
        (unit, _) = SequenceTestContext.ActiveUnit();

        return context;
    }
}
