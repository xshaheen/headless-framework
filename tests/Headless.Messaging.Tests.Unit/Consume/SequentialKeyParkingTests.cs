// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using System.Security.Claims;
using Headless.Messaging;
using Headless.Testing.Tests;
using Tests.Guarantees;
using Tests.Simulation;

namespace Tests.Consume;

/// <summary>
/// A consumer tuned <c>Sequential(onTerminalFailure: KeyFailure.Park)</c> on the real consume pipeline: a message that
/// fails for good holds the later messages of its key until an operator replays or discards it, while other keys run.
/// </summary>
public sealed class SequentialKeyParkingTests : TestBase
{
    // Past the dispatch grace, so a waiting row that was only deferred, not parked, would have been picked up again.
    private static readonly TimeSpan _PastTheDispatchGrace = TimeSpan.FromSeconds(90);

    private readonly ConcurrentQueue<string> _order = new();

    [Fact]
    [Guarantee("MSG-LANE-09")]
    public async Task should_run_the_replayed_message_and_then_the_rest_of_its_key_in_order()
    {
        // given
        var probe = _FailFirstAttemptsOf("a-1", failures: 1);
        await using var host = await PipelineHosts.StartAsync(probe, AbortToken, _Parking);
        await _ParkKeyBehindFirstMessageAsync(host, probe);

        // when
        var replayed = await _Inbox(host).ForceReprocessAsync(await _ResolveRequestAsync(host), AbortToken);

        // then
        replayed.Outcome.Should().Be(InboxOperationOutcome.Applied);
        await host.RunRetryPickupsUntilAsync(probe.WhenCompletedAsync("a-3", 1), polls: 300, AbortToken);
        _OrderOfKeyA().Should().Equal("a-1#1", "a-1#2", "a-2#1", "a-3#1");
        (await _ReadParkedKeysAsync(host)).Should().BeEmpty();
    }

    [Fact]
    [Guarantee("MSG-LANE-09")]
    public async Task should_park_the_key_again_when_the_replayed_message_fails_again()
    {
        // given
        var probe = _FailFirstAttemptsOf("a-1", failures: 2);
        await using var host = await PipelineHosts.StartAsync(probe, AbortToken, _Parking);
        await _ParkKeyBehindFirstMessageAsync(host, probe);

        // when
        var replayed = await _Inbox(host).ForceReprocessAsync(await _ResolveRequestAsync(host), AbortToken);
        await host.RunRetryPickupsUntilAsync(probe.WhenExhaustedAsync(2), polls: 300, AbortToken);
        await host.RunForAsync(_PastTheDispatchGrace, AbortToken);

        // then: the replay, not the message it replayed, holds the key now
        _OrderOfKeyA().Should().Equal("a-1#1", "a-1#2");
        var parked = (await _ReadParkedKeysAsync(host)).Should().ContainSingle().Subject;
        parked.StorageId.Should().Be(replayed.ChildStorageId!.Value);
        parked.ParkedMessages.Should().Be(2);
    }

    [Fact]
    [Guarantee("MSG-LANE-09")]
    public async Task should_run_the_rest_of_the_key_in_order_once_its_failed_message_is_discarded()
    {
        // given
        var probe = _FailFirstAttemptsOf("a-1", failures: int.MaxValue);
        await using var host = await PipelineHosts.StartAsync(probe, AbortToken, _Parking);
        await _ParkKeyBehindFirstMessageAsync(host, probe);

        // when
        var discarded = await _Inbox(host).DiscardAsync(await _ResolveRequestAsync(host), AbortToken);

        // then: the failed message never runs again
        discarded.Outcome.Should().Be(InboxOperationOutcome.Applied);
        await host.RunRetryPickupsUntilAsync(probe.WhenCompletedAsync("a-3", 1), polls: 300, AbortToken);
        _OrderOfKeyA().Should().Equal("a-1#1", "a-2#1", "a-3#1");
        (await _ReadParkedKeysAsync(host)).Should().BeEmpty();
    }

    [Fact]
    [Guarantee("MSG-LANE-09")]
    public async Task should_keep_the_key_parked_across_a_restart_and_show_it_on_every_host()
    {
        // given: a key parked on a host that then stops
        var probe = _FailFirstAttemptsOf("a-1", failures: int.MaxValue);
        var stopped = await PipelineHosts.StartAsync(probe, AbortToken, _Parking);
        await _ParkKeyBehindFirstMessageAsync(stopped, probe);
        await stopped.ShutDownAsync(AbortToken);

        // when: one host starts in its place, and another beside it
        await using var restarted = await PipelineHosts.RestartAsync(stopped, probe, AbortToken, _Parking);
        await using var beside = await PipelineHosts.StartBesideAsync(restarted, probe, AbortToken, _Parking);
        await restarted.RunForAsync(_PastTheDispatchGrace, AbortToken);

        // then
        _OrderOfKeyA().Should().Equal("a-1#1");
        var parked = await _ReadParkedKeysAsync(restarted);
        parked.Should().ContainSingle().Which.ParkedMessages.Should().Be(2);
        (await _ReadParkedKeysAsync(beside)).Should().BeEquivalentTo(parked);

        // and: a discard on the host that never ran the message releases the key for both
        await _Inbox(beside).DiscardAsync(await _ResolveRequestAsync(beside), AbortToken);
        await restarted.RunRetryPickupsUntilAsync(probe.WhenCompletedAsync("a-3", 1), polls: 300, AbortToken);
        _OrderOfKeyA().Should().Equal("a-1#1", "a-2#1", "a-3#1");
    }

    [Fact]
    public async Task should_park_the_key_of_a_message_that_expired_while_it_waited()
    {
        // given: a parked key with a message behind it that must be delivered within a minute
        var probe = _FailFirstAttemptsOf("a-1", failures: int.MaxValue);
        await using var host = await PipelineHosts.StartAsync(probe, AbortToken, _Parking);
        await _EnqueueAsync(host, "a-1", key: "a");
        await host.WithinBoundAsync(probe.WhenExhaustedAsync(1), AbortToken);
        await host.EnqueueAsync(
            "a-2",
            new QueueOptions { RoutingAffinityKey = "a", DeliverWithin = TimeSpan.FromMinutes(1) },
            AbortToken
        );
        await host.WaitForCallsAsync(StorageOperation.ParkReceivedMessage, 1, AbortToken);
        await host.RunForAsync(TimeSpan.FromMinutes(2), AbortToken);

        // when
        var first = (await _ReadParkedKeysAsync(host)).Should().ContainSingle().Subject;
        await _Inbox(host).DiscardAsync(await _ResolveRequestAsync(host), AbortToken);
        await host.RunRetryPickupsUntilAsync(probe.WhenExhaustedAsync(2), polls: 300, AbortToken);

        // then: it never ran, and it now holds the key
        _OrderOfKeyA().Should().Equal("a-1#1");
        var second = (await _ReadParkedKeysAsync(host)).Should().ContainSingle().Subject;
        second.StorageId.Should().NotBe(first.StorageId);
        second.ParkedMessages.Should().Be(0);
    }

    [Fact]
    public async Task should_run_the_waiting_messages_past_the_failed_one_when_the_consumer_stops_being_sequential()
    {
        // given: a key parked on a host that then stops
        var probe = _FailFirstAttemptsOf("a-1", failures: int.MaxValue);
        var stopped = await PipelineHosts.StartAsync(probe, AbortToken, _Parking);
        await _ParkKeyBehindFirstMessageAsync(stopped, probe);
        await stopped.ShutDownAsync(AbortToken);

        // when: its successor runs the consumer without an order, past the day a waiting message is put off for
        await using var unordered = await PipelineHosts.RestartAsync(stopped, probe, AbortToken);
        await unordered.RunForAsync(TimeSpan.FromDays(1), AbortToken);
        await unordered.RunRetryPickupsUntilAsync(probe.WhenCompletedAsync("a-3", 1), polls: 300, AbortToken);

        // then: the failed message is still listed until an operator resolves it
        probe.Attempts("a-1").Should().Be(1);
        (await _ReadParkedKeysAsync(unordered)).Should().ContainSingle().Which.ParkedMessages.Should().Be(0);
    }

    private static void _Parking(MessagingSetupBuilder setup)
    {
        setup.DefaultFailurePolicy(static policy => policy.FailOn<InvalidOperationException>());
        setup.Tune(PipelineOrderConsumer.Identity, static consumer =>
            consumer.Concurrency(4).Sequential(onTerminalFailure: KeyFailure.Park)
        );
    }

    private PipelineProbe _FailFirstAttemptsOf(string failingId, int failures) =>
        new()
        {
            Behavior = (id, attempt, _) =>
            {
                _order.Enqueue($"{id}#{attempt}");
                return string.Equals(id, failingId, StringComparison.Ordinal) && attempt <= failures
                    ? throw new InvalidOperationException("boom")
                    : ValueTask.CompletedTask;
            },
        };

    // Leaves a-1 failed for good with a-2 and a-3 parked behind it, after another key's message ran.
    private async Task _ParkKeyBehindFirstMessageAsync(SimulationHost host, PipelineProbe probe)
    {
        await _EnqueueAsync(host, "a-1", key: "a");
        await host.WithinBoundAsync(probe.WhenExhaustedAsync(1), AbortToken);

        await _EnqueueAsync(host, "a-2", key: "a");
        await _EnqueueAsync(host, "a-3", key: "a");
        await _EnqueueAsync(host, "b-1", key: "b");
        await host.WaitForCallsAsync(StorageOperation.ParkReceivedMessage, 2, AbortToken);
        await host.WithinBoundAsync(probe.WhenCompletedAsync("b-1", 1), AbortToken);

        await host.RunForAsync(_PastTheDispatchGrace, AbortToken);
        probe.Attempts("a-2").Should().Be(0, "a-1 parks the key");
        probe.Attempts("a-3").Should().Be(0, "a-1 parks the key");
    }

    private static Task _EnqueueAsync(SimulationHost host, string id, string key) =>
        host.EnqueueAsync(id, new QueueOptions { RoutingAffinityKey = key }, AbortToken);

    private IEnumerable<string> _OrderOfKeyA() =>
        _order.Where(static entry => entry.StartsWith("a-", StringComparison.Ordinal));

    private static IInboxOperationsApi _Inbox(SimulationHost host) => host.Storage.GetInboxOperationsApi();

    private static async Task<IReadOnlyList<ParkedKeyView>> _ReadParkedKeysAsync(SimulationHost host)
    {
        var page = await _Inbox(host).QueryParkedKeysAsync(new ParkedKeyQuery(), _Operator(), AbortToken);
        return page.Items;
    }

    private static async Task<InboxOperationRequest> _ResolveRequestAsync(SimulationHost host)
    {
        var parked = (await _ReadParkedKeysAsync(host)).Should().ContainSingle().Subject;
        return new InboxOperationRequest(
            Guid.NewGuid(),
            parked.IncarnationId,
            parked.Status,
            "resolve a parked key",
            _Operator()
        );
    }

    private static OperatorAuthorizationContext _Operator() =>
        new(new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, "operator-a")], "test")));
}
