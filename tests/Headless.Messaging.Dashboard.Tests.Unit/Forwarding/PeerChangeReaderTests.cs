// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using Headless.Dashboard;
using Headless.Messaging;
using Headless.Messaging.Dashboard;
using Headless.Messaging.Persistence;
using Headless.Testing;
using Headless.Testing.Tests;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Tests.Module;

namespace Tests.Forwarding;

/// <summary>
/// A stream on node A that watches one of node B's topics: B's changes reach it under B's name, B leaving discovery
/// marks only B stale, and a cursor B no longer knows restarts the feed and tells B's views to refetch.
/// </summary>
public sealed class PeerChangeReaderTests : TestBase
{
    private static readonly TimeSpan _WaitTimeout = TimeSpan.FromSeconds(10);

    // The local change reader's cap on pages per interval, which the peer reader shares.
    private const int _MaxReadsPerInterval = 10;

    private readonly TimerSignalingFakeTimeProvider _time = new(
        new DateTimeOffset(2026, 11, 8, 12, 0, 0, TimeSpan.Zero)
    );

    private readonly PeerNetwork _network = new();
    private readonly StaticDiscovery _discoveryA = new();
    private readonly RecordingOperatorLog _log = new();
    private readonly RecordingEventPublisher _publisher = new();

    public PeerChangeReaderTests()
    {
        _discoveryA.Set(ForwardingHost.Entry("node-b", "https://node-b"));
    }

    [Fact]
    public async Task should_relay_node_b_changes_under_node_b_when_a_stream_watches_a_node_b_topic()
    {
        // given
        await using var nodeB = await _StartPeerAsync("node-b");
        await using var nodeA = await _StartAAsync();
        using var reader = _Reader(nodeA);
        var started = _network.NextCallAsync(call => _IsStart(call, "node-b"));
        reader.Watch("node-b");
        await started.WaitAsync(_WaitTimeout, AbortToken);
        var change = _publisher.NextAsync(e =>
            string.Equals(e.Kind, "change", StringComparison.Ordinal)
            && string.Equals(e.Node, "node-b", StringComparison.Ordinal)
        );

        // when
        await MessagingCommandHost.InboxFailureAsync(
            nodeB.Services.GetRequiredService<IDataStorage>(),
            "order-1",
            AbortToken
        );
        _time.Advance(PeerChangeReader.PollInterval);
        await change.WaitAsync(_WaitTimeout, AbortToken);

        // then
        var relayed = (await change).Change!;
        relayed.Target.Module.Should().Be(MessagingDashboardOptions.ModuleId);
        relayed.Target.Node.Should().Be("node-b");
        _publisher.Events.Should().NotContain(e => string.Equals(e.Kind, "stale", StringComparison.Ordinal));
    }

    [Fact]
    public async Task should_relay_node_b_circuit_changes_under_node_b_when_a_stream_watches_a_node_b_topic()
    {
        // given: a circuit lives in node B's memory, so no store carries its change to node A
        await using var nodeB = await _StartPeerAsync("node-b");
        await using var nodeA = await _StartAAsync();
        using var reader = _Reader(nodeA);
        var started = _network.NextCallAsync(call => _IsStart(call, "node-b"));
        reader.Watch("node-b");
        await started.WaitAsync(_WaitTimeout, AbortToken);
        // The first change read carries the cursor node B issued, so its circuit position is taken by then.
        var reading = _network.NextCallAsync(_IsChangesRead);
        _time.Advance(PeerChangeReader.PollInterval);
        await reading.WaitAsync(_WaitTimeout, AbortToken);
        var change = _publisher.NextAsync(e =>
            string.Equals(e.Kind, "change", StringComparison.Ordinal)
            && string.Equals(e.Change!.Target.Kind, MessagingViews.CircuitKind, StringComparison.Ordinal)
        );

        // when: node B's breaker counts a failure
        await nodeB
            .Services.GetRequiredService<ICircuitBreakerStateManager>()
            .ReportFailureAsync("1:orders", 0, new TimeoutException("transient"), AbortToken);
        _time.Advance(PeerChangeReader.PollInterval);
        await change.WaitAsync(_WaitTimeout, AbortToken);

        // then
        var relayed = (await change).Change!;
        relayed.Target.Node.Should().Be("node-b");
        relayed.Target.Id.Should().Be("node-b~1:orders");
        relayed.Projection!.Value.GetProperty("consecutiveFailures").GetInt32().Should().Be(1);
    }

    [Fact]
    public async Task should_mark_only_node_b_stale_within_5_seconds_when_node_b_leaves_discovery()
    {
        // given: node A watches node B and node C, and both answer
        _discoveryA.Set(
            ForwardingHost.Entry("node-b", "https://node-b"),
            ForwardingHost.Entry("node-c", "https://node-c")
        );
        await using var nodeB = await _StartPeerAsync("node-b");
        await using var nodeC = await _StartPeerAsync("node-c");
        await using var nodeA = await _StartAAsync();
        using var reader = _Reader(nodeA);
        var startedB = _network.NextCallAsync(call => _IsStart(call, "node-b"));
        var startedC = _network.NextCallAsync(call => _IsStart(call, "node-c"));
        reader.Watch("node-b");
        reader.Watch("node-c");
        await Task.WhenAll(startedB, startedC).WaitAsync(_WaitTimeout, AbortToken);

        // One poll ensures both initial /start calls returned cursors before node-b leaves discovery.
        var firstReadB = _network.NextCallAsync(call => _IsChangesRead(call, "node-b"));
        var firstReadC = _network.NextCallAsync(call => _IsChangesRead(call, "node-c"));
        _time.Advance(PeerChangeReader.PollInterval);
        await Task.WhenAll(firstReadB, firstReadC).WaitAsync(_WaitTimeout, AbortToken);

        var stale = _publisher.NextAsync(e => string.Equals(e.Kind, "stale", StringComparison.Ordinal));

        // when: step one poll interval per node-c read so simulated time never outruns the reader loops
        var leftAt = _time.GetUtcNow();
        _discoveryA.Set(ForwardingHost.Entry("node-c", "https://node-c"));
        for (var tick = 0; tick < 5 && !stale.IsCompleted; tick++)
        {
            var nextReadC = _network.NextCallAsync(call => _IsChangesRead(call, "node-c"));
            _time.Advance(PeerChangeReader.PollInterval);
            _ = await Task.WhenAny(stale, nextReadC).WaitAsync(_WaitTimeout, AbortToken);
        }

        // then
        (await stale.WaitAsync(_WaitTimeout, AbortToken)).Node.Should().Be("node-b");
        (_time.GetUtcNow() - leftAt).Should().BeLessThanOrEqualTo(TimeSpan.FromSeconds(5));
        _publisher
            .Events.Should()
            .NotContain(e =>
                string.Equals(e.Kind, "stale", StringComparison.Ordinal)
                && !string.Equals(e.Node, "node-b", StringComparison.Ordinal)
            );
    }

    [Fact]
    public async Task should_reset_node_b_views_when_node_b_returns_to_discovery_after_its_cursor_was_dropped()
    {
        // given: node A follows node B's feed, then node B leaves discovery and node A drops its cursor
        _discoveryA.Set(ForwardingHost.Entry("node-b", "https://node-b"));
        await using var nodeB = await _StartPeerAsync("node-b");
        await using var nodeA = await _StartAAsync();
        using var reader = _Reader(nodeA);
        var started = _network.NextCallAsync(call => _IsStart(call, "node-b"));
        reader.Watch("node-b");
        await started.WaitAsync(_WaitTimeout, AbortToken);
        var stale = _publisher.NextAsync(e => string.Equals(e.Kind, "stale", StringComparison.Ordinal));
        _discoveryA.Set();
        _time.Advance(PeerDirectory.DiscoveryLifetime);
        await stale.WaitAsync(_WaitTimeout, AbortToken);
        _publisher.Events.Should().NotContain(e => string.Equals(e.Kind, "reset", StringComparison.Ordinal));
        var reset = _publisher.NextAsync(e => string.Equals(e.Kind, "reset", StringComparison.Ordinal));
        var restarted = _network.NextCallAsync(call => _IsStart(call, "node-b"));

        // when: node B comes back, and its feed starts again at its latest change
        _discoveryA.Set(ForwardingHost.Entry("node-b", "https://node-b"));
        await _AdvanceUntilDiscoveryReadAsync(_discoveryA.WhenReadAsync());
        await Task.WhenAll(reset, restarted).WaitAsync(_WaitTimeout, AbortToken);

        // then: node B's views refetch, because changes made while it was gone are not in the new feed
        (await reset).Node.Should().Be("node-b");
    }

    [Fact]
    public async Task should_restart_the_feed_and_reset_node_b_views_when_node_b_no_longer_knows_the_cursor()
    {
        // given
        await using var nodeB = await _StartPeerAsync("node-b");
        await using var nodeA = await _StartAAsync();
        using var reader = _Reader(nodeA);
        var started = _network.NextCallAsync(call => _IsStart(call, "node-b"));
        reader.Watch("node-b");
        await started.WaitAsync(_WaitTimeout, AbortToken);
        var reset = _publisher.NextAsync(e => string.Equals(e.Kind, "reset", StringComparison.Ordinal));
        var restarted = _network.NextCallAsync(call => _IsStart(call, "node-b"));

        // when: node B answers every read with a cursor it does not know, as after a restart
        _network.Answer("node-b", request =>
            request.RequestUri!.AbsolutePath.EndsWith("/peer/changes", StringComparison.Ordinal)
                ? new HttpResponseMessage(HttpStatusCode.Gone)
                : null
        );
        _time.Advance(PeerChangeReader.PollInterval);
        await reset.WaitAsync(_WaitTimeout, AbortToken);
        _time.Advance(PeerChangeReader.PollInterval);
        await restarted.WaitAsync(_WaitTimeout, AbortToken);

        // then
        (await reset).Node.Should().Be("node-b");
        _publisher.Events.Should().NotContain(e => string.Equals(e.Kind, "stale", StringComparison.Ordinal));
    }

    [Fact]
    public async Task should_read_node_b_pages_in_the_same_interval_while_node_b_has_more()
    {
        // given: node B's feed holds three pages, the first two full
        await using var nodeB = await _StartPeerAsync("node-b");
        await using var nodeA = await _StartAAsync();
        _network.Answer("node-b", request => _Page(request, page => page < 3));
        using var reader = _Reader(nodeA);
        var firstRead = _network.NextCallAsync(_IsChangesRead);
        var thirdChange = _publisher.NextAsync(e =>
            string.Equals(e.Change?.Target.Id, "run-3", StringComparison.Ordinal)
        );
        await _WatchForOneIntervalAsync(reader, firstRead);

        // when: the clock stops, so no later interval can read the next pages
        await thirdChange.WaitAsync(TimeSpan.FromSeconds(10), AbortToken);

        // then
        _publisher
            .Events.Where(e => string.Equals(e.Kind, "change", StringComparison.Ordinal))
            .Select(e => e.Change!.Target.Id)
            .Should()
            .Equal("run-1", "run-2", "run-3");
        _network.Calls.Count(_IsChangesRead).Should().Be(3);
    }

    [Fact]
    public async Task should_read_at_most_10_node_b_pages_in_one_interval()
    {
        // given: node B's feed always has more
        await using var nodeB = await _StartPeerAsync("node-b");
        await using var nodeA = await _StartAAsync();
        _network.Answer("node-b", request => _Page(request, _ => true));
        using var reader = _Reader(nodeA);
        var firstRead = _network.NextCallAsync(_IsChangesRead);
        var lastAllowed = _publisher.NextAsync(e =>
            string.Equals(e.Change?.Target.Id, $"run-{_MaxReadsPerInterval}", StringComparison.Ordinal)
        );
        await _WatchForOneIntervalAsync(reader, firstRead);

        // when: the clock stops after the interval's first read
        await lastAllowed.WaitAsync(_WaitTimeout, AbortToken);
        await Task.Run(static () => { }, AbortToken);

        // then: no 11th page is read until the next interval opens
        _network.Calls.Count(_IsChangesRead).Should().Be(_MaxReadsPerInterval);

        var nextIntervalPage = _publisher.NextAsync(e =>
            string.Equals(e.Change?.Target.Id, $"run-{_MaxReadsPerInterval + 1}", StringComparison.Ordinal)
        );
        _time.Advance(PeerChangeReader.PollInterval);
        await nextIntervalPage.WaitAsync(_WaitTimeout, AbortToken);
    }

    [Fact]
    public async Task should_stop_reading_node_b_when_its_last_watcher_leaves()
    {
        // given
        await using var nodeB = await _StartPeerAsync("node-b");
        await using var nodeA = await _StartAAsync();
        using var reader = _Reader(nodeA);
        reader.Watch("node-b");
        reader.Watch("node-b");

        // when
        reader.Unwatch("node-b");
        var stillWatched = reader.IsWatching("node-b");
        reader.Unwatch("node-b");

        // then
        stillWatched.Should().BeTrue();
        reader.IsWatching("node-b").Should().BeFalse();
    }

    [Fact]
    public async Task should_send_nothing_and_mark_nothing_stale_when_a_stream_watches_a_node_discovery_does_not_list()
    {
        // given
        await using var nodeA = await _StartAAsync();
        using var reader = _Reader(nodeA);

        // when: a stream names a node no discovery entry has, and the reader is given time to read it
        var timersBefore = _time.TimersCreated;
        reader.Watch("node-x");
        await _time.WhenTimersCreated(timersBefore + 1).WaitAsync(_WaitTimeout, AbortToken);
        await _AdvanceForAsync(TimeSpan.FromSeconds(6));

        // then
        reader.IsWatching("node-x").Should().BeTrue();
        reader.IsRelaying("node-x").Should().BeFalse();
        _network.Calls.Should().BeEmpty();
        _publisher.Events.Should().BeEmpty();
    }

    [Fact]
    public async Task should_start_relaying_node_b_when_discovery_lists_it_after_a_stream_watched_it()
    {
        // given: discovery lists no node yet when the stream watches node B
        _discoveryA.Set();
        await using var nodeB = await _StartPeerAsync("node-b");
        await using var nodeA = await _StartAAsync();
        using var reader = _Reader(nodeA);
        var timersBefore = _time.TimersCreated;
        reader.Watch("node-b");
        await _time.WhenTimersCreated(timersBefore + 1).WaitAsync(_WaitTimeout, AbortToken);
        await _AdvanceForAsync(TimeSpan.FromSeconds(4));
        var relayingBefore = reader.IsRelaying("node-b");
        var callsBefore = _network.Calls.Count;
        var started = _network.NextCallAsync(call => _IsStart(call, "node-b"));

        // when: node B joins discovery, and time passes with no other call reading discovery
        _discoveryA.Set(ForwardingHost.Entry("node-b", "https://node-b"));
        await _AdvanceUntilDiscoveryReadAsync(_discoveryA.WhenReadAsync());
        await started.WaitAsync(_WaitTimeout, AbortToken);

        // then
        relayingBefore.Should().BeFalse();
        callsBefore.Should().Be(0);
        reader.IsRelaying("node-b").Should().BeTrue();
        _publisher.Events.Should().NotContain(e => string.Equals(e.Kind, "stale", StringComparison.Ordinal));
    }

    private PeerChangeReader _Reader(WebApplication node) =>
        ActivatorUtilities.CreateInstance<PeerChangeReader>(node.Services, _publisher);

    private static bool _IsChangesRead(PeerNetwork.SentCall call) => _IsChangesRead(call, "node-b");

    private static bool _IsChangesRead(PeerNetwork.SentCall call, string host) =>
        string.Equals(call.Uri.Host, host, StringComparison.Ordinal)
        && call.Uri.AbsolutePath.EndsWith("/peer/changes", StringComparison.Ordinal);

    // Answers node B's change reads from a feed of one change per page: the start cursor reads page 1, and page N's
    // cursor reads page N + 1.
    private static HttpResponseMessage? _Page(HttpRequestMessage request, Func<int, bool> hasMore)
    {
        if (!request.RequestUri!.AbsolutePath.EndsWith("/peer/changes", StringComparison.Ordinal))
        {
            return null;
        }

        var cursor = QueryHelpers.ParseQuery(request.RequestUri.Query)["cursor"].ToString();
        var page = cursor.StartsWith("page-", StringComparison.Ordinal)
            ? int.Parse(cursor["page-".Length..], CultureInfo.InvariantCulture) + 1
            : 1;
        var batch = new DashboardChangeBatch
        {
            Changes =
            [
                new DashboardChange
                {
                    Target = new ObjectRef
                    {
                        Module = MessagingDashboardOptions.ModuleId,
                        Kind = "received",
                        Id = $"run-{page}",
                    },
                    Version = page.ToString(CultureInfo.InvariantCulture),
                },
            ],
            Cursor = $"page-{page}",
            HasMore = hasMore(page),
        };

        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = JsonContent.Create(batch, options: MessagingForwarding.JsonOptions),
        };
    }

    private static bool _IsStart(PeerNetwork.SentCall call, string host) =>
        string.Equals(call.Uri.Host, host, StringComparison.Ordinal)
        && call.Uri.AbsolutePath.EndsWith("/peer/changes/start", StringComparison.Ordinal);

    private async Task<WebApplication> _StartPeerAsync(string name)
    {
        var app = await ForwardingHost.StartAsync(name, _network, new StaticDiscovery(), _time, _log, AbortToken);
        _network.Add(name, app);

        return app;
    }

    private Task<WebApplication> _StartAAsync() =>
        ForwardingHost.StartAsync("node-a", _network, _discoveryA, _time, _log, AbortToken);

    // Moves the shared clock in whole poll intervals while yielding to the thread pool between ticks.
    private async Task _AdvanceForAsync(TimeSpan duration)
    {
        for (var passed = TimeSpan.Zero; passed < duration; passed += PeerChangeReader.PollInterval)
        {
            _time.Advance(PeerChangeReader.PollInterval);
            await Task.Run(static () => { }, AbortToken);
        }
    }

    // Steps the clock across back-off ticks until discovery returns the new entries, stopping before any forwarded call
    // is signed so simulated time never outruns ForwardingAuthenticationHandler's clock-skew window. One advance is not
    // enough: a read already in flight can cache the old entries at the advanced time, and nothing would move the clock
    // past that entry's lifetime. The signal must belong to the entries: a tick queued earlier can read the new ones
    // before this method runs, and a wait for a later read would step the clock while the call to that node is on its way.
    private async Task _AdvanceUntilDiscoveryReadAsync(Task discoveryRead)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(AbortToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));

        while (!discoveryRead.IsCompleted && !timeout.IsCancellationRequested)
        {
            _time.Advance(PeerChangeReader.PollInterval);
            await Task.Run(static () => { }, AbortToken);
        }

        discoveryRead.IsCompleted.Should().BeTrue("the reader should refresh discovery");
    }

    // Watches node B and lets exactly one poll interval pass. The start call needs no clock, so it is awaited in real
    // time; the timer already exists by then, and one advance of the interval queues exactly one tick, which the
    // reader takes whether or not it is waiting yet. Stepping the clock until the first read is sent instead can pass
    // a second interval while that read is still on its way, and the extra tick reads again after the drain.
    private async Task _WatchForOneIntervalAsync(PeerChangeReader reader, Task firstRead)
    {
        var started = _network.NextCallAsync(call => _IsStart(call, "node-b"));
        reader.Watch("node-b");
        await started.WaitAsync(_WaitTimeout, AbortToken);

        _time.Advance(PeerChangeReader.PollInterval);
        await firstRead.WaitAsync(_WaitTimeout, AbortToken);
    }
}
