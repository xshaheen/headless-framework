// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Messaging;
using Headless.Messaging.Redis;
using Headless.Testing.Tests;
using Microsoft.Extensions.Time.Testing;

namespace Tests;

public sealed class RedisConsumerNamesTests : TestBase
{
    private readonly InMemoryConsumerNameLeases _leases = new();
    private readonly FakeTimeProvider _time = new();

    [Fact]
    public async Task should_give_live_clients_of_one_group_distinct_slots_and_other_groups_their_own()
    {
        // given
        var names = _Names("host-a");

        // when
        await using var first = await names.AcquireAsync(MessageLane.Queue, "orders", AbortToken);
        await using var second = await names.AcquireAsync(MessageLane.Queue, "orders", AbortToken);
        await using var other = await names.AcquireAsync(MessageLane.Queue, "billing", AbortToken);
        await using var otherLane = await names.AcquireAsync(MessageLane.Bus, "orders", AbortToken);

        // then
        first.Name.Should().Be("orders:host-a:0");
        second.Name.Should().Be("orders:host-a:1");
        other.Name.Should().Be("billing:host-a:0");
        otherLane.Name.Should().Be("orders:host-a:0");
    }

    [Fact]
    public async Task should_give_two_processes_with_the_same_host_name_different_names()
    {
        // given - two instances stand in for two processes on one machine that share one Redis
        var firstProcess = _Names("host-a");
        var secondProcess = _Names("host-a");

        // when
        await using var first = await firstProcess.AcquireAsync(MessageLane.Queue, "orders", AbortToken);
        await using var second = await secondProcess.AcquireAsync(MessageLane.Queue, "orders", AbortToken);

        // then
        first.Name.Should().Be("orders:host-a:0");
        second.Name.Should().Be("orders:host-a:1");
    }

    [Fact]
    public async Task should_give_a_restarted_process_the_name_its_earlier_run_released()
    {
        // given
        var earlierRun = await _Names("host-a").AcquireAsync(MessageLane.Queue, "orders", AbortToken);
        await using var otherProcess = await _Names("host-a").AcquireAsync(MessageLane.Queue, "orders", AbortToken);

        // when
        await earlierRun.DisposeAsync();
        await earlierRun.DisposeAsync();
        await using var restarted = await _Names("host-a").AcquireAsync(MessageLane.Queue, "orders", AbortToken);

        // then
        restarted.Name.Should().Be("orders:host-a:0");
        otherProcess.Name.Should().Be("orders:host-a:1");
    }

    [Fact]
    public async Task should_key_the_lease_by_host_prefix_and_lane()
    {
        // given
        var names = new RedisConsumerNames("host-a", "tenant-1", _leases.Streams(), Logger, _time);

        // when
        await using var queue = await names.AcquireAsync(MessageLane.Queue, "orders", AbortToken);
        await using var bus = await names.AcquireAsync(MessageLane.Bus, "orders", AbortToken);

        // then
        _leases
            .HeldKeys.Should()
            .BeEquivalentTo(
                "tenant-1:headless:messaging:consumers:queue:orders:host-a:0",
                "tenant-1:headless:messaging:consumers:bus:orders:host-a:0"
            );
    }

    [Fact]
    public async Task should_fail_when_every_slot_is_held()
    {
        // given
        var streams = Substitute.For<IRedisStreamManager>();
        streams
            .TryLeaseConsumerNameAsync(
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<TimeSpan>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(false);
        var names = new RedisConsumerNames("host-a", "", streams, Logger, _time);

        // when
        var act = async () => await names.AcquireAsync(MessageLane.Queue, "orders", AbortToken);

        // then
        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*orders*host-a*");
        await streams
            .Received(RedisConsumerNames.MaxSlots)
            .TryLeaseConsumerNameAsync(
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<TimeSpan>(),
                Arg.Any<CancellationToken>()
            );
    }

    [Fact]
    public async Task should_keep_the_name_while_renewals_find_the_lease_held()
    {
        // given
        var lease = await _Names("host-a").AcquireAsync(MessageLane.Queue, "orders", AbortToken);

        // when
        await _RenewAsync(times: 3);
        await lease.DisposeAsync();

        // then
        _leases.Renewals.Should().Be(3);
        lease.Lost.IsCancellationRequested.Should().BeFalse();
        _leases.HeldKeys.Should().BeEmpty();
    }

    [Fact]
    public async Task should_keep_the_name_through_a_failed_renewal()
    {
        // given
        var lease = await _Names("host-a").AcquireAsync(MessageLane.Queue, "orders", AbortToken);
        _leases.RenewFault = static () => new InvalidOperationException("Redis is unreachable.");
        await _RenewAsync(times: 1);

        // when
        _leases.RenewFault = static () => null;
        await _RenewAsync(times: 1);
        await lease.DisposeAsync();

        // then
        _leases.Renewals.Should().Be(2);
        lease.Lost.IsCancellationRequested.Should().BeFalse();
    }

    [Fact]
    public async Task should_report_the_name_lost_and_leave_the_new_holders_key_when_a_renewal_finds_it_taken()
    {
        // given
        var lease = await _Names("host-a").AcquireAsync(MessageLane.Queue, "orders", AbortToken);
        var lost = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        // when
        using (lease.Lost.Register(() => lost.TrySetResult()))
        {
            _leases.GiveToAnotherClient("headless:messaging:consumers:queue:orders:host-a:0");
            _time.Advance(RedisConsumerNames.RenewEvery);
            await lost.Task.WaitAsync(AbortToken);
        }

        await lease.DisposeAsync();
        await using var next = await _Names("host-a").AcquireAsync(MessageLane.Queue, "orders", AbortToken);

        // then
        _leases.HeldKeys.Should().Contain("headless:messaging:consumers:queue:orders:host-a:0");
        next.Name.Should().Be("orders:host-a:1");
    }

    [Fact]
    public async Task should_report_the_name_lost_once_lease_time_elapses_across_failed_renewals()
    {
        // given - every renewal fails during an outage
        var lease = await _Names("host-a").AcquireAsync(MessageLane.Queue, "orders", AbortToken);
        _leases.RenewFault = static () => new InvalidOperationException("Redis is unreachable.");
        var lost = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        using (lease.Lost.Register(() => lost.TrySetResult()))
        {
            // 10s and 20s failed renewals still stay within the 30s lease
            await _RenewAsync(times: 2);
            lease.Lost.IsCancellationRequested.Should().BeFalse();

            // At 30s (LeaseTime), the key has expired on Redis so the lease must be declared lost locally
            // without issuing a third unbounded renewal call
            _time.Advance(RedisConsumerNames.RenewEvery);
            await lost.Task.WaitAsync(TimeSpan.FromSeconds(5), AbortToken);
        }

        _leases.Renewals.Should().Be(2);
        await lease.DisposeAsync();
    }

    [Fact]
    public async Task should_report_the_name_lost_when_a_renewal_hangs_past_lease_time()
    {
        // given - a renewal call that never answers
        var streams = Substitute.For<IRedisStreamManager>();
        var renewStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var neverAnswers = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        streams
            .TryLeaseConsumerNameAsync(
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<TimeSpan>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(true);
        streams
            .RenewConsumerNameLeaseAsync(
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<TimeSpan>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(_ =>
            {
                renewStarted.TrySetResult();
                return neverAnswers.Task;
            });

        var names = new RedisConsumerNames("host-a", "", streams, Logger, _time);
        var lease = await names.AcquireAsync(MessageLane.Queue, "orders", AbortToken);
        var lost = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        using (lease.Lost.Register(() => lost.TrySetResult()))
        {
            // Tick 1 at 10s starts the hung renewal; advancing the remaining 20s reaches LeaseTime (30s)
            _time.Advance(RedisConsumerNames.RenewEvery);
            await renewStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), AbortToken);

            _time.Advance(RedisConsumerNames.LeaseTime - RedisConsumerNames.RenewEvery);
            await lost.Task.WaitAsync(TimeSpan.FromSeconds(5), AbortToken);
        }

        await lease.DisposeAsync();
    }

    private RedisConsumerNames _Names(string hostName) => new(hostName, "", _leases.Streams(), Logger, _time);

    // Each tick starts one renewal; waiting for it keeps the count exact.
    private async Task _RenewAsync(int times)
    {
        for (var i = 0; i < times; i++)
        {
            _time.Advance(RedisConsumerNames.RenewEvery);
            await _leases.RenewalsSettled.WaitAsync(AbortToken);
        }
    }
}
