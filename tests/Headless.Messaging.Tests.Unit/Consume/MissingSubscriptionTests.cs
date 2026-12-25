// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Messaging;
using Headless.Messaging.Internal;
using Headless.Messaging.Persistence;
using Headless.Testing.Tests;
using Tests.Guarantees;
using Tests.Simulation;

namespace Tests.Consume;

/// <summary>
/// What happens to a stored message whose runtime subscription the running hosts do not have, on the real pipeline: it
/// waits without spending a retry, a host that attaches the subscription runs it, and it fails once when none does.
/// </summary>
/// <remarks>
/// A row is stored through the write a delivery makes on arrival, and nothing else runs for that delivery, which is
/// everything a host leaves behind when it dies there. Stopping a host instead would let it release its work first.
/// </remarks>
public sealed class MissingSubscriptionTests : TestBase
{
    private const string _Identity = "tests.pipeline.runtime";
    private const string _OtherIdentity = "tests.pipeline.runtime-other";

    // The default of MessagingOptions.MissingSubscriptionTimeout.
    private static readonly TimeSpan _WaitLimit = TimeSpan.FromHours(24);

    // Past the time a fresh row keeps off retry pickup, so its next poll finds it due.
    private static readonly TimeSpan _PastGrace = TimeSpan.FromMinutes(5);

    [Fact]
    [Guarantee("MSG-RETRY-12")]
    public async Task should_hold_a_dead_hosts_message_until_another_host_attaches_its_subscription()
    {
        // given: the host that stored the message died, and the one still running never attaches the subscription
        var probe = new PipelineProbe();
        await using var host = await PipelineHosts.StartAsync(probe, AbortToken);
        await _StoreAsync(host, "m-1", _Identity);

        // when: retry pickup finds it due, again and again
        await host.RunRetryPickupAsync(_PastGrace, AbortToken);
        await host.RunRetryPickupAsync(TimeSpan.FromHours(1), AbortToken);
        await host.RunRetryPickupAsync(PipelineHosts.PollInterval, AbortToken);

        // then: it waits as it was stored
        var waiting = (await host.ReceivedRowsAsync(AbortToken)).Should().ContainSingle().Subject;
        waiting.StatusName.Should().Be(StatusName.Scheduled);
        waiting.Retries.Should().Be(0);
        waiting.LockedUntil.Should().BeNull();
        probe.Exhausted.Should().BeEmpty();

        // and: a host that attaches the subscription runs it at its next poll
        await using var second = await PipelineHosts.StartBesideAsync(host, probe, AbortToken);
        await using var subscription = await _SubscribeAsync(second, probe, _Identity);
        await second.RunRetryPickupsUntilAsync(probe.WhenCompletedAsync("m-1", 1), polls: 5, AbortToken);
        await host.WaitForEveryRowAsync(static row => row.StatusName is StatusName.Succeeded, AbortToken);
        probe.Attempts("m-1").Should().Be(1);
        (await host.ReceivedRowsAsync(AbortToken)).Should().ContainSingle().Which.Retries.Should().Be(0);
        probe.Exhausted.Should().BeEmpty();
    }

    [Fact]
    [Guarantee("MSG-RETRY-12")]
    public async Task should_fail_a_message_once_when_no_host_attaches_its_subscription_within_the_limit()
    {
        // given: two hosts poll, and neither has the subscription
        var probe = new PipelineProbe();
        await using var host = await PipelineHosts.StartAsync(probe, AbortToken);
        await using var second = await PipelineHosts.StartBesideAsync(host, probe, AbortToken);
        await _StoreAsync(host, "m-1", _Identity);

        // when: the message has waited almost as long as it may
        await host.RunRetryPickupAsync(_WaitLimit, AbortToken);
        await second.WhenRetryPickupParkedAsync(AbortToken);

        // then
        (await host.ReceivedRowsAsync(AbortToken))
            .Should()
            .ContainSingle()
            .Which.StatusName.Should()
            .Be(StatusName.Scheduled);
        probe.Exhausted.Should().BeEmpty();

        // when: the limit passes on both hosts
        await host.RunRetryPickupAsync(_PastGrace, AbortToken);
        await host.WithinBoundAsync(probe.WhenExhaustedAsync(1), AbortToken);
        await host.RunRetryPickupAsync(_PastGrace, AbortToken);
        await second.WhenRetryPickupParkedAsync(AbortToken);

        // then
        var failed = (await host.ReceivedRowsAsync(AbortToken)).Should().ContainSingle().Subject;
        failed.StatusName.Should().Be(StatusName.Failed);
        failed.NextRetryAt.Should().BeNull();
        failed.Retries.Should().Be(0);
        probe.Exhausted.Should().ContainSingle().Which.Exception.Should().BeOfType<SubscriberNotFoundException>();
        probe.Attempts("m-1").Should().Be(0);
    }

    [Fact]
    public async Task should_not_restart_the_wait_of_an_expired_message_while_another_one_is_ending()
    {
        // given: two messages of one missing subscription, the second stored a minute later, and an OnTerminal that
        // still runs for the first when the second one's time is up
        var probe = new PipelineProbe();
        var firstEnding = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var host = await PipelineHosts.StartAsync(probe, AbortToken, setup =>
        {
            // Longer than the minute the clock moves while the first call is held.
            setup.Options.RetryPolicy.OnTerminalTimeout = TimeSpan.FromMinutes(5);
            setup.Options.RetryPolicy.OnTerminal = async (info, cancellationToken) =>
            {
                firstEnding.TrySetResult();
                await release.Task.WaitAsync(cancellationToken);
                await probe.RecordExhaustedAsync(info, cancellationToken);
            };
        });
        await _StoreAsync(host, "m-1", _Identity);
        await host.RunRetryPickupAsync(TimeSpan.FromMinutes(1), AbortToken);
        await _StoreAsync(host, "m-2", _Identity);
        await host.RunRetryPickupAsync(_WaitLimit, AbortToken, awaitHandedOffWork: false);
        await host.WithinBoundAsync(firstEnding.Task, AbortToken);

        // when
        await host.RunRetryPickupAsync(TimeSpan.FromMinutes(1), AbortToken, awaitHandedOffWork: false);
        release.SetResult();

        // then: the second one ends too, instead of waiting another day
        await host.WithinBoundAsync(probe.WhenExhaustedAsync(2), AbortToken);
        (await host.ReceivedRowsAsync(AbortToken))
            .Should()
            .HaveCount(2)
            .And.OnlyContain(static row => row.StatusName == StatusName.Failed && row.NextRetryAt == null);
    }

    [Fact]
    public async Task should_put_back_a_message_whose_identity_the_host_runs_for_another_message_name()
    {
        // given: the host runs the message's identity, but for another message, and claims one row per poll
        var probe = new PipelineProbe();
        await using var host = await PipelineHosts.StartAsync(probe, AbortToken, static setup =>
            setup.Options.RetryBatchSize = 1
        );
        await using var sameIdentity = await _SubscribeAsync(host, probe, _Identity, "tests.pipeline.other");
        await using var other = await _SubscribeAsync(host, probe, _OtherIdentity);
        await _StoreAsync(host, "m-1", _Identity);
        host.Advance(TimeSpan.FromMilliseconds(1));
        await _StoreAsync(host, "m-2", _OtherIdentity);

        // when: the message without a subscription is claimed first
        await host.RunRetryPickupAsync(_PastGrace, AbortToken);
        await host.RunRetryPickupAsync(PipelineHosts.PollInterval, AbortToken);

        // then: it gave its place to the other subscription's message, and spent nothing
        probe.Completions("m-2").Should().Be(1);
        probe.Attempts("m-1").Should().Be(0);
        var waiting = await host.WaitForRowAsync(
            static row => row.StatusName is StatusName.Scheduled && row.LockedUntil is null,
            AbortToken
        );
        waiting.Retries.Should().Be(0);
        probe.Exhausted.Should().BeEmpty();

        // and: it still fails once a day passed since it was stored, though each poll moved its due time
        await host.RunRetryPickupAsync(_WaitLimit, AbortToken);
        await host.WithinBoundAsync(probe.WhenExhaustedAsync(1), AbortToken);
        (await host.ReceivedRowsAsync(AbortToken))
            .Should()
            .ContainSingle(static row => row.StatusName == StatusName.Failed)
            .Which.Retries.Should()
            .Be(0);
    }

    [Fact]
    public async Task should_keep_the_due_time_of_an_old_message_when_its_subscription_detaches_after_the_claim()
    {
        // given: two messages stored longer ago than the limit whose retries come due now, and a handler that holds the
        // first retry, so the other one is claimed and waits behind it
        var retryDelay = _WaitLimit;
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var probe = new PipelineProbe
        {
            Behavior = async (id, attempt, cancellationToken) =>
            {
                if (attempt == 1)
                {
                    throw new TimeoutException("dependency down");
                }

                if (started.TrySetResult(id))
                {
                    await held.Task.WaitAsync(cancellationToken);
                }
            },
        };
        await using var host = await PipelineHosts.StartAsync(probe, AbortToken, setup =>
            setup.DefaultFailurePolicy(policy => policy.Delayed(1, retryDelay, retryDelay))
        );
        var subscription = await _SubscribeAsync(host, probe, _Identity);
        await _StoreAsync(host, "m-1", _Identity);
        await _StoreAsync(host, "m-2", _Identity);
        await host.RunRetryPickupAsync(_PastGrace, AbortToken);
        var scheduled = await host.ReceivedRowsAsync(AbortToken);
        scheduled.Should().HaveCount(2).And.OnlyContain(static row => row.StatusName == StatusName.Failed);
        await host.RunRetryPickupAsync(retryDelay, AbortToken, awaitHandedOffWork: false);
        await host.WithinBoundAsync(started.Task, AbortToken);
        var running = await started.Task;
        var behind = string.Equals(running, "m-1", StringComparison.Ordinal) ? "m-2" : "m-1";

        // when: the subscription detaches before the message behind the running one starts
        await host.WithinBoundAsync(subscription.DisposeAsync().AsTask(), AbortToken);
        held.SetResult();
        await host.WithinBoundAsync(probe.WhenCompletedAsync(running, 1), AbortToken);

        // then: it waits with the due time and the retries it had
        var waiting = await host.WaitForRowAsync(
            static row => row.StatusName is StatusName.Failed && row.LockedUntil is null,
            AbortToken
        );
        var before = scheduled.Single(row => row.StorageId == waiting.StorageId);
        waiting.NextRetryAt.Should().Be(before.NextRetryAt);
        waiting.Retries.Should().Be(before.Retries);
        probe.Attempts(behind).Should().Be(1);
        probe.Exhausted.Should().BeEmpty();

        // and: attaching the subscription again runs it
        await using var again = await _SubscribeAsync(host, probe, _Identity);
        await host.RunRetryPickupsUntilAsync(probe.WhenCompletedAsync(behind, 1), polls: 5, AbortToken);
    }

    [Fact]
    public async Task should_put_back_a_queued_delivery_whose_subscription_detached_before_it_ran()
    {
        // given: a delivery that waits for its turn holds the subscription it arrived for
        var probe = new PipelineProbe();
        await using var host = await PipelineHosts.StartAsync(probe, AbortToken);
        var subscription = await _SubscribeAsync(host, probe, _Identity);
        var queued = await _StoreAsync(host, "m-1", _Identity);
        var due = queued.NextRetryAt;
        var descriptor = _Descriptor(host, queued);
        await subscription.DisposeAsync();

        // when: its turn comes after the subscription detached
        await _ExecuteAsync(host, queued, descriptor);

        // then
        var waiting = (await host.ReceivedRowsAsync(AbortToken)).Should().ContainSingle().Subject;
        waiting.StatusName.Should().Be(StatusName.Scheduled);
        waiting.Retries.Should().Be(0);
        waiting.NextRetryAt.Should().Be(due);
        waiting.LockedUntil.Should().BeNull();
        probe.Exhausted.Should().BeEmpty();
    }

    [Fact]
    public async Task should_run_a_queued_delivery_on_the_subscription_that_replaced_its_own()
    {
        // given
        var replaced = new PipelineProbe();
        var probe = new PipelineProbe();
        await using var host = await PipelineHosts.StartAsync(probe, AbortToken);
        await using var first = await _SubscribeAsync(host, replaced, _Identity);
        var queued = await _StoreAsync(host, "m-1", _Identity);
        var descriptor = _Descriptor(host, queued);
        await using var second = await _SubscribeAsync(host, probe, _Identity, handlerId: "tests.pipeline.replacement");

        // when
        await _ExecuteAsync(host, queued, descriptor);

        // then
        probe.Completions("m-1").Should().Be(1);
        replaced.Attempts("m-1").Should().Be(0);
        (await host.ReceivedRowsAsync(AbortToken))
            .Should()
            .ContainSingle()
            .Which.StatusName.Should()
            .Be(StatusName.Succeeded);
    }

    [Fact]
    public async Task should_run_a_stored_message_on_a_wildcard_subscription_that_matches_its_name()
    {
        // given
        var probe = new PipelineProbe();
        await using var host = await PipelineHosts.StartAsync(probe, AbortToken);
        await _StoreAsync(host, "m-1", _Identity);
        await using var subscription = await _SubscribeAsync(host, probe, _Identity, "tests.pipeline.*");

        // when
        await host.RunRetryPickupAsync(_PastGrace, AbortToken);

        // then
        probe.Completions("m-1").Should().Be(1);
        (await host.ReceivedRowsAsync(AbortToken))
            .Should()
            .ContainSingle()
            .Which.StatusName.Should()
            .Be(StatusName.Succeeded);
    }

    private static async Task<MediumMessage> _StoreAsync(SimulationHost host, string id, string identity)
    {
        var headers = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            [Headers.MessageId] = id,
            [Headers.MessageName] = PipelineOrder.Name,
            [Headers.ConsumerIdentity] = identity,
        };

        return await host.Storage.StoreReceivedMessageAsync(
            PipelineOrder.Name,
            identity,
            new MediumMessage
            {
                StorageId = Guid.Empty,
                Origin = new Message(headers, new PipelineOrder(id)),
                Content = string.Empty,
                Lane = MessageLane.Bus,
            },
            AbortToken
        );
    }

    private static async Task<RuntimeSubscriptionHandle> _SubscribeAsync(
        SimulationHost host,
        PipelineProbe probe,
        string identity,
        string messageName = PipelineOrder.Name,
        string? handlerId = null
    )
    {
        return await host.GetRequiredService<IRuntimeSubscriber>()
            .SubscribeAsync<PipelineOrder>(
                (context, _, cancellationToken) =>
                    probe.HandleAsync(context.Message.Id, host.Clock.GetUtcNow(), cancellationToken),
                new RuntimeSubscriptionOptions
                {
                    MessageName = messageName,
                    Identity = identity,
                    HandlerId = handlerId ?? identity,
                    DuplicateBehavior = RuntimeSubscriptionDuplicateBehavior.Replace,
                },
                AbortToken
            );
    }

    private static ConsumerExecutorDescriptor _Descriptor(SimulationHost host, MediumMessage message)
    {
        host.GetRequiredService<MethodMatcherCache>()
            .TryGetStoredMessageExecutor(message, out var descriptor)
            .Should()
            .BeTrue();

        return descriptor!;
    }

    private static async Task _ExecuteAsync(
        SimulationHost host,
        MediumMessage message,
        ConsumerExecutorDescriptor descriptor
    )
    {
        await host.WithinBoundAsync(
            host.GetRequiredService<ISubscribeExecutor>().ExecuteAsync(message, host.Services, descriptor, AbortToken),
            AbortToken
        );
    }
}
