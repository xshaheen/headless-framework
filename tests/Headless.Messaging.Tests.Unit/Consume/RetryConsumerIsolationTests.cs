// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using Headless.Messaging;
using Headless.Primitives;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Tests.Simulation;

namespace Tests.Consume;

/// <summary>A queue message for the second consumer on the lane; its <see cref="Id"/> names it in the probe's records.</summary>
public sealed record IsolatedPipelineOrder(string Id)
{
    public const string Name = "tests.pipeline.isolated-order";

    public static readonly SignalTopic<IsolatedPipelineOrder> Topic = new(Name);
}

/// <summary>Hands every <see cref="IsolatedPipelineOrder"/> to the test's <see cref="PipelineProbe"/>.</summary>
[QueueConsumer(Identity)]
public sealed class IsolatedPipelineOrderConsumer(PipelineProbe probe, TimeProvider clock)
    : IConsume<IsolatedPipelineOrder>
{
    public const string Identity = "tests.pipeline.isolated-orders";

    public async ValueTask<Result> ConsumeAsync(
        ConsumeContext<IsolatedPipelineOrder> context,
        CancellationToken cancellationToken
    )
    {
        await probe.HandleAsync(context.Message.Id, clock.GetUtcNow(), cancellationToken);

        return Result.Success;
    }
}

/// <summary>
/// Two consumers on one lane through the real consume pipeline, against the simulated broker and store: a slow
/// consumer's persisted retries never hold another consumer's retries, run one at a time in the order they fell due,
/// keep their claims while they wait, and give their claims back when the host stops.
/// </summary>
public sealed class RetryConsumerIsolationTests : TestBase
{
    private const int _SlowRows = 150;
    private const int _OtherRows = 5;

    private static readonly TimeSpan _RetryDelay = TimeSpan.FromSeconds(60);

    // A delayed retry falls due within its delay plus 20% jitter, and retry pickup sees it on its next poll.
    private static readonly TimeSpan _PastRetryDelay = (_RetryDelay * 1.2) + PipelineHosts.PollInterval;

    private readonly TaskCompletionSource _slowGate = new(TaskCreationOptions.RunContinuationsAsynchronously);

    // PipelineProbe notifies WhenAttemptsAsync before invoking Behavior, so tests wait on this signal
    // after _slowRetries records the retry instead of racing _Behavior's entry.
    private readonly TaskCompletionSource _firstSlowRetryBlocked = new(
        TaskCreationOptions.RunContinuationsAsynchronously
    );
    private readonly ConcurrentQueue<string> _slowRetries = new();

    [Fact]
    public async Task should_run_another_consumers_retries_while_a_slow_consumer_holds_a_large_backlog()
    {
        // given: the slow consumer's backlog with the other consumer's rows enqueued in between, every row failed once
        var probe = new PipelineProbe { Behavior = _Behavior };
        await using var host = await PipelineHosts.StartAsync(
            probe,
            AbortToken,
            _Configure,
            configureServices: _ConfigureServices
        );
        var slowIds = Enumerable.Range(0, _SlowRows).Select(static i => $"slow-{i}").ToArray();
        var otherIds = Enumerable.Range(0, _OtherRows).Select(static i => $"other-{i}").ToArray();
        for (var i = 0; i < _SlowRows; i++)
        {
            await host.EnqueueAsync(slowIds[i], AbortToken);
            if (i % (_SlowRows / _OtherRows) == 0)
            {
                await _EnqueueOtherAsync(host, otherIds[i / (_SlowRows / _OtherRows)]);
            }
        }

        var failed = await _WaitForRowsAsync(host, _SlowRows + _OtherRows, _IsWaitingForRetry);
        var slowInDueOrder = _InDueOrder(failed, slowIds);

        // when: one pickup claims every row, the slow consumer's first retry blocks on its gate
        var keeperArmedAfter = host.Clock.WaitMark;
        await host.RunRetryPickupAsync(_PastRetryDelay, AbortToken, awaitHandedOffWork: false);

        // then: every one of the other consumer's retries ran while the slow consumer's first retry was still running
        await host.WithinBoundAsync(Task.WhenAll(otherIds.Select(id => probe.WhenCompletedAsync(id, 1))), AbortToken);
        await host.WithinBoundAsync(_firstSlowRetryBlocked.Task, AbortToken);
        _slowRetries.Should().Equal([slowInDueOrder[0]], "the slow consumer runs one retry at a time");

        // and: its queued rows keep their claims well past the lease the pickup stamped, so no pickup can take them
        var policy = host.GetRequiredService<IOptions<MessagingOptions>>().Value.RetryPolicy;
        var keeperTick = _KeeperTick(policy);
        var renewalInterval = policy.ResolveLeaseRenewalInterval();
        keeperTick.Should().BeLessThan(renewalInterval);
        var pickedUpAt = host.Clock.GetUtcNow();
        var nextRenewalDueAt = pickedUpAt + renewalInterval;
        await _WhenLeaseLoopParkedAsync(host, keeperArmedAfter, keeperTick);
        while (host.Clock.GetUtcNow() - pickedUpAt < policy.DispatchTimeout * 2)
        {
            var stepMark = host.Clock.WaitMark;
            var renewalsBefore = host.Storage.CallsFinished(StorageOperation.RenewReceiveLease);
            await host.RunRetryPickupAsync(keeperTick, AbortToken, awaitHandedOffWork: false);
            await _WhenLeaseLoopParkedAsync(host, stepMark, keeperTick);
            if (host.Clock.GetUtcNow() >= nextRenewalDueAt)
            {
                await host.WaitForCallsAsync(StorageOperation.RenewReceiveLease, renewalsBefore + 1, AbortToken);
                await _WhenLeaseLoopParkedAsync(host, stepMark, renewalInterval);
                nextRenewalDueAt = host.Clock.GetUtcNow() + renewalInterval;
            }
        }

        var claimable = await host.Storage.Inner.GetReceivedMessagesOfNeedRetryAsync(
            MessageLane.Queue,
            filter: null,
            AbortToken
        );
        claimable.Should().BeEmpty("every queued row is still claimed by the host that queued it");
        _slowRetries.Should().ContainSingle();

        // when: the slow consumer's gate opens
        _slowGate.SetResult();

        // then: each of its rows runs once more, one at a time, in the order the rows fell due
        await host.WithinBoundAsync(probe.WhenCompletedAsync(slowInDueOrder[^1], 1), AbortToken);
        _slowRetries.Should().Equal(slowInDueOrder);
        await _WaitForRowsAsync(host, _SlowRows + _OtherRows, static row => row.StatusName == StatusName.Succeeded);
    }

    [Fact]
    public async Task should_put_off_a_busy_consumers_next_claim_and_run_the_other_consumers_rows_claimed_with_it()
    {
        // given: one claim takes four rows, so the slow consumer's six rows take two claims, the other consumer's rows
        // falling due after all of them
        var probe = new PipelineProbe { Behavior = _Behavior };
        await using var host = await PipelineHosts.StartAsync(
            probe,
            AbortToken,
            setup =>
            {
                _Configure(setup);
                setup.Options.RetryBatchSize = 4;
            },
            configureServices: _ConfigureServices
        );
        var slowIds = Enumerable.Range(0, 6).Select(static i => $"slow-{i}").ToArray();
        var otherIds = new[] { "other-0", "other-1" };
        foreach (var id in slowIds)
        {
            await host.EnqueueAsync(id, AbortToken);
        }

        await _WaitForRowsAsync(host, slowIds.Length, _IsWaitingForRetry);

        // The jitter spreads the slow rows over a fifth of the delay, so the other rows are enqueued past that spread.
        host.Advance(_RetryDelay / 3);
        foreach (var id in otherIds)
        {
            await _EnqueueOtherAsync(host, id);
        }

        var failed = await _WaitForRowsAsync(host, slowIds.Length + otherIds.Length, _IsWaitingForRetry);
        var slowInDueOrder = _InDueOrder(failed, slowIds);
        var firstClaim = slowInDueOrder[..4];
        var secondClaim = slowInDueOrder[4..];

        // and: the first claim takes four of the slow consumer's rows; the first one blocks and the rest wait behind it
        await host.RunRetryPickupAsync(_PastRetryDelay, AbortToken, awaitHandedOffWork: false);
        await host.WithinBoundAsync(_firstSlowRetryBlocked.Task, AbortToken);
        _slowRetries.Should().Equal([firstClaim[0]]);
        var deferralsBefore = host.Storage.CallsFinished(StorageOperation.DeferReceivedRetry);

        // when: the next pickup claims the slow consumer's last two rows and the other consumer's rows
        await host.RunRetryPickupAsync(PipelineHosts.PollInterval, AbortToken, awaitHandedOffWork: false);

        // then: the other consumer's rows run in that pickup
        await host.WithinBoundAsync(Task.WhenAll(otherIds.Select(id => probe.WhenCompletedAsync(id, 1))), AbortToken);

        // and: the slow consumer's newly claimed rows are put back for a later poll, unclaimed and with no retry spent
        host.Storage.CallsFinished(StorageOperation.DeferReceivedRetry)
            .Should()
            .Be(deferralsBefore + secondClaim.Length);
        var rows = await _RowsAsync(host);
        foreach (var id in secondClaim)
        {
            var before = _Row(failed, id);
            var after = _Row(rows, id);
            after.StatusName.Should().Be(StatusName.Failed);
            after.Retries.Should().Be(before.Retries, "putting a busy consumer's row back spends no retry");
            after.LockedUntil.Should().BeNull();
            after.NextRetryAt.Should().BeAfter(host.Clock.GetUtcNow());
            probe.Attempts(id).Should().Be(1);
        }

        // and: once the gate opens, the first claim runs in due order, then the put-back rows on a later poll. They were
        // put back to one due time together, so their order between themselves is not kept.
        _slowGate.SetResult();
        await host.RunRetryPickupsUntilAsync(
            Task.WhenAll(slowIds.Select(id => probe.WhenCompletedAsync(id, 1))),
            polls: 10,
            AbortToken
        );
        _slowRetries.Take(firstClaim.Length).Should().Equal(firstClaim);
        _slowRetries.Skip(firstClaim.Length).Should().BeEquivalentTo(secondClaim);
    }

    [Fact]
    public async Task should_give_back_the_claims_of_queued_retries_when_the_host_stops()
    {
        // given: the slow consumer's first retry blocks, and its other rows wait in its queue holding their claims
        var probe = new PipelineProbe { Behavior = _Behavior };
        var stopped = await PipelineHosts.StartAsync(
            probe,
            AbortToken,
            _Configure,
            configureServices: _ConfigureServices
        );
        var slowIds = Enumerable.Range(0, 4).Select(static i => $"slow-{i}").ToArray();
        IReadOnlyList<MessageView> failed;
        string[] slowInDueOrder;
        await using (stopped)
        {
            foreach (var id in slowIds)
            {
                await stopped.EnqueueAsync(id, AbortToken);
            }

            failed = await _WaitForRowsAsync(stopped, slowIds.Length, _IsWaitingForRetry);
            slowInDueOrder = _InDueOrder(failed, slowIds);
            await stopped.RunRetryPickupAsync(_PastRetryDelay, AbortToken, awaitHandedOffWork: false);
            await stopped.WithinBoundAsync(_firstSlowRetryBlocked.Task, AbortToken);
            _slowRetries.Should().Equal([slowInDueOrder[0]]);

            // when
            await stopped.ShutDownAsync(AbortToken);
        }

        // then: the rows that never started are unclaimed, with their retries intact
        var rows = await _RowsAsync(stopped);
        foreach (var id in slowInDueOrder[1..])
        {
            var row = _Row(rows, id);
            row.LockedUntil.Should().BeNull("a stop gives back the claim of a retry that never started");
            row.Retries.Should().Be(_Row(failed, id).Retries);
            probe.Attempts(id).Should().Be(1);
        }

        // and: a new host's first pickup claims them at once and runs them
        _slowGate.SetResult();
        await using var host = await PipelineHosts.RestartAsync(
            stopped,
            probe,
            AbortToken,
            _Configure,
            _ConfigureServices
        );
        await host.RunRetryPickupAsync(PipelineHosts.PollInterval, AbortToken);
        foreach (var id in slowInDueOrder[1..])
        {
            probe.Completions(id).Should().Be(1);
        }
    }

    // Every first delivery fails, so each row waits for one delayed retry; the slow consumer's retries wait on its gate.
    private ValueTask _Behavior(string id, int attempt, CancellationToken cancellationToken)
    {
        if (attempt == 1)
        {
            throw new InvalidOperationException("first delivery fails");
        }

        if (!id.StartsWith("slow-", StringComparison.Ordinal))
        {
            return ValueTask.CompletedTask;
        }

        _slowRetries.Enqueue(id);
        _firstSlowRetryBlocked.TrySetResult();
        return new ValueTask(_slowGate.Task.WaitAsync(cancellationToken));
    }

    private static void _Configure(MessagingSetupBuilder setup)
    {
        setup.AddConsumer<IsolatedPipelineOrderConsumer>();
        setup.DefaultFailurePolicy(policy => policy.Delayed(1, _RetryDelay, _RetryDelay));

        // Fixed, so the test does not depend on the machine's processor count.
        setup.Options.RetryPolicy.ConsumeRetryConcurrency = 4;
    }

    private static void _ConfigureServices(IServiceCollection services)
    {
        services.ConfigureMessaging(messaging => messaging.Message(IsolatedPipelineOrder.Topic, MessageLanes.Both));
    }

    // The keeper of a queued row passes on this tick, so one pickup per tick gives it every pass it counts to a renewal.
    private static TimeSpan _KeeperTick(RetryPolicyOptions policy)
    {
        var quarterGrace = policy.InitialDispatchGrace / 4;
        var renewal = policy.ResolveLeaseRenewalInterval();
        return quarterGrace < renewal ? quarterGrace : renewal;
    }

    /// <summary>
    /// Waits, without moving time, until a lease-keeping loop (the queued rows' keeper or the running attempt's lease
    /// renewal loop) has run the pass the last advance released and waits on its next <paramref name="interval"/>: a
    /// wait of that length armed after <paramref name="armedAfter"/>.
    /// </summary>
    /// <remarks>
    /// Each pass runs on a thread-pool continuation after its timer fires on the advancing thread, and nothing else the
    /// driver waits for depends on it. Under load that continuation can run many steps late; each step it misses delays
    /// its renewal past the claim's end so the next pickup takes the rows back or cancels the running attempt. Each
    /// renewal call is bounded by a timeout of at most <paramref name="interval"/> too, so the loop's own wait is told
    /// apart once no such timeout is pending.
    /// </remarks>
    private static async Task _WhenLeaseLoopParkedAsync(SimulationHost host, long armedAfter, TimeSpan interval)
    {
        while (true)
        {
            var mark = host.Clock.WaitMark;
            await host.WithinBoundAsync(
                host.Clock.WhenNoTimerDueWithinAsync(
                    interval,
                    static state => state is CancellationTokenSource,
                    AbortToken
                ),
                AbortToken
            );

            if (host.Clock.WaitMark == mark && host.Clock.PendingWaitsArmedSince(armedAfter).Contains(interval))
            {
                return;
            }

            await host.WithinBoundAsync(host.Clock.WhenWaitArmedAsync(mark, AbortToken), AbortToken);
        }
    }

    private static bool _IsWaitingForRetry(MessageView row) =>
        row.StatusName == StatusName.Failed && row.NextRetryAt is not null && row.LockedUntil is null;

    private static string[] _InDueOrder(IReadOnlyList<MessageView> rows, IEnumerable<string> ids)
    {
        return
        [
            .. ids.Select(id => (Id: id, Row: _Row(rows, id)))
                .OrderBy(static entry => entry.Row.NextRetryAt)
                .ThenBy(static entry => entry.Row.StorageId)
                .Select(static entry => entry.Id),
        ];
    }

    private static MessageView _Row(IEnumerable<MessageView> rows, string id)
    {
        // The stored body may be escaped JSON, so the id is matched as a whole word rather than as a quoted string.
        var pattern = new Regex($@"(?<![\w-]){Regex.Escape(id)}(?![\w-])", RegexOptions.None, TimeSpan.FromSeconds(1));
        return rows.Single(row => row.Content is { } content && pattern.IsMatch(content));
    }

    private static async Task _EnqueueOtherAsync(SimulationHost host, string id)
    {
        await using var scope = host.Services.CreateAsyncScope();
        await scope
            .ServiceProvider.GetRequiredService<IQueue>()
            .EnqueueAsync(IsolatedPipelineOrder.Topic, new IsolatedPipelineOrder(id), AbortToken);
    }

    private static async Task<IReadOnlyList<MessageView>> _RowsAsync(SimulationHost host)
    {
        var rows = new List<MessageView>();
        foreach (var name in (string[])[PipelineOrder.Name, IsolatedPipelineOrder.Name])
        {
            var page = await host
                .Storage.GetMonitoringApi()
                .GetMessagesAsync(
                    new MessageQuery
                    {
                        MessageType = MessageType.Subscribe,
                        Name = name,
                        CurrentPage = 0,
                        PageSize = 500,
                    },
                    AbortToken
                );
            rows.AddRange(page.Items);
        }

        return rows;
    }

    // Rows change only through the store, so they are read again after each store call, without moving time.
    private static async Task<IReadOnlyList<MessageView>> _WaitForRowsAsync(
        SimulationHost host,
        int count,
        Func<MessageView, bool> predicate
    )
    {
        while (true)
        {
            var mark = host.Storage.CallMark;
            var rows = await _RowsAsync(host);
            if (rows.Count == count && rows.All(predicate))
            {
                return rows;
            }

            await host.WithinBoundAsync(host.Storage.WhenCallFinishedAsync(mark, AbortToken), AbortToken);
        }
    }
}
