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
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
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
        await Task.WhenAll(restarted, reset).WaitAsync(_WaitTimeout, AbortToken);

        // then
        (await reset).Node.Should().Be("node-b");
        _publisher.Events.Should().NotContain(e => string.Equals(e.Kind, "stale", StringComparison.Ordinal));
    }

    [Fact]
    public async Task should_acquire_new_start_cursor_before_publishing_node_reset_on_gone_so_circuit_changes_are_not_dropped()
    {
        // given: node A follows node B's feed
        await using var nodeB = await _StartPeerAsync("node-b");
        await using var nodeA = await _StartAAsync();
        using var reader = _Reader(nodeA);
        var started = _network.NextCallAsync(call => _IsStart(call, "node-b"));
        reader.Watch("node-b");
        await started.WaitAsync(_WaitTimeout, AbortToken);
        var firstRead = _network.NextCallAsync(_IsChangesRead);
        _time.Advance(PeerChangeReader.PollInterval);
        await firstRead.WaitAsync(_WaitTimeout, AbortToken);

        var startCalls = 0;
        var goneReturned = false;
        _network.Answer("node-b", request =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/peer/changes/start", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref startCalls);
                return null;
            }

            if (!goneReturned && request.RequestUri.AbsolutePath.EndsWith("/peer/changes", StringComparison.Ordinal))
            {
                goneReturned = true;
                return new HttpResponseMessage(HttpStatusCode.Gone);
            }

            return null;
        });

        var reset = _publisher.NextAsync(e => string.Equals(e.Kind, "reset", StringComparison.Ordinal));

        // when: node B answers 410 Gone on the next tick
        _time.Advance(PeerChangeReader.PollInterval);
        await reset.WaitAsync(_WaitTimeout, AbortToken);

        // then: the new start cursor was already acquired before node.reset was published
        Volatile.Read(ref startCalls).Should().Be(1);

        // when: a circuit change occurs immediately after node.reset (during the browser's reset refetch)
        var circuitChange = _publisher.NextAsync(e =>
            string.Equals(e.Kind, "change", StringComparison.Ordinal)
            && string.Equals(e.Change!.Target.Kind, MessagingViews.CircuitKind, StringComparison.Ordinal)
        );
        await nodeB
            .Services.GetRequiredService<ICircuitBreakerStateManager>()
            .ReportFailureAsync("1:orders", 0, new TimeoutException("transient"), AbortToken);
        _time.Advance(PeerChangeReader.PollInterval);
        await circuitChange.WaitAsync(_WaitTimeout, AbortToken);

        // then: the circuit change is relayed instead of dropped in a poll gap
        (await circuitChange).Change!.Target.Id.Should().Be("node-b~1:orders");
    }

    [Fact]
    public async Task should_not_publish_node_reset_on_gone_until_start_cursor_is_acquired_when_start_fails()
    {
        // given: node A follows node B's feed
        await using var nodeB = await _StartPeerAsync("node-b");
        await using var nodeA = await _StartAAsync();
        using var reader = _Reader(nodeA);
        var started = _network.NextCallAsync(call => _IsStart(call, "node-b"));
        reader.Watch("node-b");
        await started.WaitAsync(_WaitTimeout, AbortToken);
        var firstRead = _network.NextCallAsync(_IsChangesRead);
        _time.Advance(PeerChangeReader.PollInterval);
        await firstRead.WaitAsync(_WaitTimeout, AbortToken);

        // when: node B answers 410 Gone and then fails /peer/changes/start with 503
        _network.Answer("node-b", request =>
            request.RequestUri!.AbsolutePath.EndsWith("/peer/changes", StringComparison.Ordinal)
                ? new HttpResponseMessage(HttpStatusCode.Gone)
            : request.RequestUri.AbsolutePath.EndsWith("/peer/changes/start", StringComparison.Ordinal)
                ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
            : null
        );
        var stale = _publisher.NextAsync(e => string.Equals(e.Kind, "stale", StringComparison.Ordinal));
        _time.Advance(PeerChangeReader.PollInterval);
        await stale.WaitAsync(_WaitTimeout, AbortToken);

        // then: node is marked stale and node.reset is deferred until a new cursor is acquired
        _publisher.Events.Should().NotContain(e => string.Equals(e.Kind, "reset", StringComparison.Ordinal));

        // when: node B recovers and serves /peer/changes/start again
        var recovered = _publisher.NextAsync(e => string.Equals(e.Kind, "fresh", StringComparison.Ordinal));
        _network.Answer("node-b", null);
        await _AdvanceUntilAsync(recovered, "the reader should recover after /start succeeds");

        // then: node.reset is published once the new start cursor is acquired
        _publisher
            .Events.Should()
            .Contain(e =>
                string.Equals(e.Kind, "reset", StringComparison.Ordinal)
                && string.Equals(e.Node, "node-b", StringComparison.Ordinal)
            );
    }

    [Fact]
    public async Task should_publish_node_reset_when_initial_start_fails_and_later_recovers()
    {
        // given: node B fails the initial /peer/changes/start call before coming online
        await using var nodeB = await _StartPeerAsync("node-b");
        await using var nodeA = await _StartAAsync();
        _network.Answer("node-b", request =>
            request.RequestUri!.AbsolutePath.EndsWith("/peer/changes/start", StringComparison.Ordinal)
                ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
                : null
        );
        using var reader = _Reader(nodeA);
        var stale = _publisher.NextAsync(e => string.Equals(e.Kind, "stale", StringComparison.Ordinal));

        reader.Watch("node-b");
        await stale.WaitAsync(_WaitTimeout, AbortToken);

        var recovered = _publisher.NextAsync(e => string.Equals(e.Kind, "fresh", StringComparison.Ordinal));

        // when: node B recovers and answers /peer/changes/start on a subsequent tick
        _network.Answer("node-b", null);
        await _AdvanceUntilAsync(recovered, "the reader should recover after initial /start failure");

        // then: node.reset went out before node.stale(false) so open views refetch data changed while node B was down
        (await recovered).Node.Should().Be("node-b");
        _publisher
            .Events.Should()
            .Contain(e =>
                string.Equals(e.Kind, "reset", StringComparison.Ordinal)
                && string.Equals(e.Node, "node-b", StringComparison.Ordinal)
            );
    }

    [Fact]
    public async Task should_treat_start_200_with_missing_cursor_as_failed_read_and_reset_when_it_recovers()
    {
        // given: node B answers /peer/changes/start with 200 OK and an empty JSON object (missing cursor)
        await using var nodeB = await _StartPeerAsync("node-b");
        await using var nodeA = await _StartAAsync();
        _network.Answer("node-b", request =>
            request.RequestUri!.AbsolutePath.EndsWith("/peer/changes/start", StringComparison.Ordinal)
                ? new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{}", System.Text.Encoding.UTF8, "application/json"),
                }
                : null
        );
        using var reader = _Reader(nodeA);
        var stale = _publisher.NextAsync(e => string.Equals(e.Kind, "stale", StringComparison.Ordinal));

        // when: first /start returns {} and marks node B stale, then node B recovers before the next /start
        reader.Watch("node-b");
        await stale.WaitAsync(_WaitTimeout, AbortToken);

        var recovered = _publisher.NextAsync(e => string.Equals(e.Kind, "fresh", StringComparison.Ordinal));
        _network.Answer("node-b", null);
        await _AdvanceUntilAsync(recovered, "the reader should recover after missing-cursor /start");

        // then: the null-cursor start was treated as stale and recovery published node.reset
        (await stale).Node.Should().Be("node-b");
        (await recovered).Node.Should().Be("node-b");
        _publisher
            .Events.Should()
            .Contain(e =>
                string.Equals(e.Kind, "reset", StringComparison.Ordinal)
                && string.Equals(e.Node, "node-b", StringComparison.Ordinal)
            );
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("""{"cursor":"c2","changes":null}""")]
    [InlineData("""{"cursor":"c2","changes":[null]}""")]
    [InlineData("""{"cursor":"c2","changes":[{"target":null,"version":"1"}]}""")]
    [InlineData(
        """{"cursor":"c2","changes":[{"target":{"module":"messaging","kind":"published","id":"1"},"version":null}]}"""
    )]
    [InlineData(
        """{"cursor":"c2","changes":[{"target":{"module":"messaging","kind":"published","id":""},"version":"1"}]}"""
    )]
    public async Task should_mark_peer_stale_and_keep_loop_alive_when_changes_batch_has_missing_fields(
        string malformedBody
    )
    {
        // given: node B starts normally, then answers /peer/changes with a 200 JSON missing required properties
        await using var nodeB = await _StartPeerAsync("node-b");
        await using var nodeA = await _StartAAsync();
        using var reader = _Reader(nodeA);
        var started = _network.NextCallAsync(call => _IsStart(call, "node-b"));
        reader.Watch("node-b");
        await started.WaitAsync(_WaitTimeout, AbortToken);

        _network.Answer("node-b", request =>
            request.RequestUri!.AbsolutePath.EndsWith("/peer/changes", StringComparison.Ordinal)
                ? new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(malformedBody, System.Text.Encoding.UTF8, "application/json"),
                }
                : null
        );
        var stale = _publisher.NextAsync(e => string.Equals(e.Kind, "stale", StringComparison.Ordinal));

        // when: malformed batch arrives, then peer resumes healthy responses with a real change
        _time.Advance(PeerChangeReader.PollInterval);
        await stale.WaitAsync(_WaitTimeout, AbortToken);

        var recovered = _publisher.NextAsync(e => string.Equals(e.Kind, "fresh", StringComparison.Ordinal));
        var nextChange = _publisher.NextAsync(e =>
            string.Equals(e.Kind, "change", StringComparison.Ordinal)
            && string.Equals(e.Node, "node-b", StringComparison.Ordinal)
        );
        _network.Answer("node-b", null);
        await MessagingCommandHost.InboxFailureAsync(
            nodeB.Services.GetRequiredService<IDataStorage>(),
            "order-recovered",
            AbortToken
        );
        await _AdvanceUntilAsync(
            Task.WhenAll(recovered, nextChange),
            "the reader should recover and publish the next good batch"
        );

        // then: loop stayed alive, rejected the malformed batch without publishing it, and published the next good batch
        (await stale).Node.Should().Be("node-b");
        (await recovered).Node.Should().Be("node-b");
        (await nextChange).Change!.Version.Should().NotBeNullOrEmpty();
    }

    [Fact]
    public async Task should_mark_peer_stale_when_changes_batch_reports_unavailable_sources_and_recover_when_cleared()
    {
        // given: node B starts normally, then answers /peer/changes with a partial batch naming an unavailable store
        await using var nodeB = await _StartPeerAsync("node-b");
        await using var nodeA = await _StartAAsync();
        using var reader = _Reader(nodeA);
        var started = _network.NextCallAsync(call => _IsStart(call, "node-b"));
        reader.Watch("node-b");
        await started.WaitAsync(_WaitTimeout, AbortToken);

        const string degradedBody = """
            {
              "cursor": "c2",
              "unavailableSources": ["secondary"],
              "changes": [
                {
                  "target": { "module": "messaging", "kind": "received", "id": "msg-healthy" },
                  "version": "10",
                  "projection": { "id": "msg-healthy" }
                }
              ],
              "hasMore": false
            }
            """;

        _network.Answer("node-b", request =>
            request.RequestUri!.AbsolutePath.EndsWith("/peer/changes", StringComparison.Ordinal)
                ? new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(degradedBody, System.Text.Encoding.UTF8, "application/json"),
                }
                : null
        );
        var stale = _publisher.NextAsync(e => string.Equals(e.Kind, "stale", StringComparison.Ordinal));
        var healthyChange = _publisher.NextAsync(e =>
            string.Equals(e.Kind, "change", StringComparison.Ordinal)
            && string.Equals(e.Change?.Target.Id, "msg-healthy", StringComparison.Ordinal)
        );

        // when: degraded batch arrives, then peer's unavailable sources clear on a subsequent poll
        _time.Advance(PeerChangeReader.PollInterval);
        await Task.WhenAll(stale, healthyChange).WaitAsync(_WaitTimeout, AbortToken);

        var recovered = _publisher.NextAsync(e => string.Equals(e.Kind, "fresh", StringComparison.Ordinal));
        _network.Answer("node-b", request =>
            request.RequestUri!.AbsolutePath.EndsWith("/peer/changes", StringComparison.Ordinal)
                ? new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        """{"cursor":"c3","unavailableSources":[],"changes":[],"hasMore":false}""",
                        System.Text.Encoding.UTF8,
                        "application/json"
                    ),
                }
                : null
        );
        await _AdvanceUntilAsync(recovered, "the reader should clear stale once unavailableSources is empty");

        // then: node B was marked stale while still relaying healthy-store changes, and cleared stale when recovered
        (await stale).Node.Should().Be("node-b");
        (await healthyChange).Node.Should().Be("node-b");
        (await recovered).Node.Should().Be("node-b");
        _publisher.Events.Should().NotContain(e => string.Equals(e.Kind, "reset", StringComparison.Ordinal));
    }

    [Fact]
    public async Task should_mark_peer_stale_log_one_warning_and_recover_when_a_change_read_throws_an_unexpected_exception()
    {
        // given: node B starts normally, then the next /peer/changes read throws an unexpected non-JSON exception
        using var logs = new RecordingLoggerProvider();
        await using var nodeB = await _StartPeerAsync("node-b");
        await using var nodeA = await _StartAAsync(logs);
        using var reader = _Reader(nodeA);
        var started = _network.NextCallAsync(call => _IsStart(call, "node-b"));
        reader.Watch("node-b");
        await started.WaitAsync(_WaitTimeout, AbortToken);

        var threw = 0;
        _network.Answer("node-b", request =>
            request.RequestUri!.AbsolutePath.EndsWith("/peer/changes", StringComparison.Ordinal)
            && Interlocked.Exchange(ref threw, 1) == 0
                ? throw new InvalidOperationException("Unexpected peer handler failure.")
                : null
        );
        var stale = _publisher.NextAsync(e => string.Equals(e.Kind, "stale", StringComparison.Ordinal));

        // when: the unexpected failure occurs on one tick, then the next good read succeeds
        _time.Advance(PeerChangeReader.PollInterval);
        await stale.WaitAsync(_WaitTimeout, AbortToken);

        var recovered = _publisher.NextAsync(e => string.Equals(e.Kind, "fresh", StringComparison.Ordinal));
        var nextChange = _publisher.NextAsync(e =>
            string.Equals(e.Kind, "change", StringComparison.Ordinal)
            && string.Equals(e.Node, "node-b", StringComparison.Ordinal)
        );
        await MessagingCommandHost.InboxFailureAsync(
            nodeB.Services.GetRequiredService<IDataStorage>(),
            "order-after-throw",
            AbortToken
        );
        await _AdvanceUntilAsync(
            Task.WhenAll(recovered, nextChange),
            "the reader should recover and publish the next good batch after an unexpected exception"
        );

        // then: the reader stayed alive, logged one warning, marked stale, and recovered on the next good read
        (await stale).Node.Should().Be("node-b");
        (await recovered).Node.Should().Be("node-b");
        (await nextChange).Change!.Version.Should().NotBeNullOrEmpty();
        logs.Entries.Where(static entry =>
                entry.Level == LogLevel.Warning
                && entry.Category.EndsWith(nameof(PeerChangeReader), StringComparison.Ordinal)
            )
            .Should()
            .ContainSingle()
            .Which.Exception.Should()
            .BeOfType<InvalidOperationException>();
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

    [Fact]
    public async Task should_not_publish_stale_or_reset_from_a_superseded_watch_after_unwatch_and_rewatch()
    {
        // given: watch 1 starts healthy; on the next discovery refresh, watch 1 is unwatched and replaced by watch 2
        // while watch 1's discovery read is still in flight, and watch 1's read then returns an empty peer list.
        var clock = new TimerDisposalFakeTimeProvider(new DateTimeOffset(2026, 11, 8, 12, 0, 0, TimeSpan.Zero));
        var discovery = new SwitchingDiscovery(ForwardingHost.Entry("node-b", "https://node-b"));
        await using var nodeB = await ForwardingHost.StartAsync(
            "node-b",
            _network,
            new StaticDiscovery(),
            clock,
            _log,
            AbortToken
        );
        _network.Add("node-b", nodeB);
        await using var nodeA = await ForwardingHost.StartAsync(
            "node-a",
            _network,
            new StaticDiscovery(),
            clock,
            _log,
            AbortToken,
            configure: services => services.Replace(ServiceDescriptor.Singleton<INodeDiscoveryProvider>(discovery))
        );
        using var reader = _Reader(nodeA);

        var started1 = _network.NextCallAsync(call => _IsStart(call, "node-b"));
        reader.Watch("node-b");
        await started1.WaitAsync(_WaitTimeout, AbortToken);

        // Capture watch 1's poll loop PeriodicTimer (the most recent PollInterval timer created before /start).
        var watch1LoopDisposed = clock.WhenLastTimerDisposed(PeerChangeReader.PollInterval);

        var watch1RefreshEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseWatch1Refresh = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var intercepted = 0;

        discovery.OnRead = async _ =>
        {
            if (Interlocked.Exchange(ref intercepted, 1) == 0)
            {
                watch1RefreshEntered.TrySetResult();
                await releaseWatch1Refresh.Task.WaitAsync(_WaitTimeout, AbortToken);
                // Return empty for watch 1 (ignoring its cancellation) after Unwatch + replacement Watch ran.
                return [];
            }

            return [ForwardingHost.Entry("node-b", "https://node-b")];
        };

        // Advance past DiscoveryLifetime so watch 1 triggers a discovery refresh on the next poll tick.
        clock.Advance(PeerDirectory.DiscoveryLifetime);
        await watch1RefreshEntered.Task.WaitAsync(_WaitTimeout, AbortToken);

        var started2 = _network.NextCallAsync(call => _IsStart(call, "node-b"));
        var stale = _publisher.NextAsync(e => string.Equals(e.Kind, "stale", StringComparison.Ordinal));

        // Watch 2 creates two poll timers, one to wait for discovery and then one for its loop. Holding the second keeps
        // watch 2 after its discovery lookup and before its first read. CreateTimer is synchronous, so the hold blocks.
        var watch2LoopEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseWatch2Loop = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var watch2Timers = 0;

        clock.CreatingTimer = period =>
        {
            if (period == PeerChangeReader.PollInterval && Interlocked.Increment(ref watch2Timers) == 2)
            {
                watch2LoopEntered.TrySetResult();
                releaseWatch2Loop.Task.Wait(_WaitTimeout, AbortToken);
            }
        };

        // when: watch 1 is unwatched and replaced by watch 2 while watch 1's read is still in flight
        reader.Unwatch("node-b");
        reader.Watch("node-b");
        await watch2LoopEntered.Task.WaitAsync(_WaitTimeout, AbortToken);

        // Watch 1's read now returns, and its loop disposes its timer once that read is fully handled.
        releaseWatch1Refresh.TrySetResult();
        await watch1LoopDisposed.WaitAsync(_WaitTimeout, AbortToken);

        // Only now does watch 2 make its first read.
        releaseWatch2Loop.TrySetResult();
        _ = await Task.WhenAny(started2, stale).WaitAsync(_WaitTimeout, AbortToken);

        // then: watch 2 starts relaying node-b, and nothing is marked stale or reset
        _publisher.Events.Should().NotContain(e => string.Equals(e.Kind, "stale", StringComparison.Ordinal));
        _publisher.Events.Should().NotContain(e => string.Equals(e.Kind, "reset", StringComparison.Ordinal));
        started2.IsCompleted.Should().BeTrue("the replacement watch should start relaying node-b");
        reader.IsRelaying("node-b").Should().BeTrue();
    }

    // create-timer: tracks ITimer disposal so tests wait for a stopped watch's PeriodicTimer to exit cleanly.
    private sealed class TimerDisposalFakeTimeProvider(DateTimeOffset startDateTime) : FakeTimeProvider(startDateTime)
    {
        private readonly Lock _lock = new();
        private readonly Dictionary<TimeSpan, TrackedTimer> _lastByPeriod = [];

        public Task WhenLastTimerDisposed(TimeSpan period)
        {
            lock (_lock)
            {
                return _lastByPeriod.TryGetValue(period, out var timer)
                    ? timer.Disposed
                    : throw new InvalidOperationException($"No timer was created with period {period}.");
            }
        }

        /// <summary>Runs on the thread creating a timer, before the timer exists, so a test can hold that caller.</summary>
        public Action<TimeSpan>? CreatingTimer { get; set; }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            CreatingTimer?.Invoke(period);

            var tracked = new TrackedTimer(base.CreateTimer(callback, state, dueTime, period));
            lock (_lock)
            {
                _lastByPeriod[period] = tracked;
            }

            return tracked;
        }

        private sealed class TrackedTimer(ITimer inner) : ITimer
        {
            private readonly TaskCompletionSource _disposed = new(TaskCreationOptions.RunContinuationsAsynchronously);

            public Task Disposed => _disposed.Task;

            public bool Change(TimeSpan dueTime, TimeSpan period) => inner.Change(dueTime, period);

            public void Dispose()
            {
                inner.Dispose();
                _disposed.TrySetResult();
            }

            public async ValueTask DisposeAsync()
            {
                await inner.DisposeAsync().ConfigureAwait(false);
                _disposed.TrySetResult();
            }
        }
    }

    private sealed class SwitchingDiscovery(params DashboardNode[] initial) : INodeDiscoveryProvider
    {
        public Func<CancellationToken, Task<IList<DashboardNode>>>? OnRead { get; set; }

        public Task<IList<DashboardNode>> GetNodesAsync(
            string? ns = null,
            CancellationToken cancellationToken = default
        )
        {
            return OnRead is { } onRead
                ? onRead(cancellationToken)
                : Task.FromResult<IList<DashboardNode>>([.. initial]);
        }

        public Task<DashboardNode?> GetNodeAsync(
            string nodeName,
            string? ns = null,
            CancellationToken cancellationToken = default
        ) => Task.FromResult<DashboardNode?>(null);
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

    private Task<WebApplication> _StartAAsync(RecordingLoggerProvider? logs = null)
    {
        Action<IServiceCollection>? configure = logs is null
            ? null
            : services => services.AddLogging(logging => logging.SetMinimumLevel(LogLevel.Trace).AddProvider(logs));

        return ForwardingHost.StartAsync(
            "node-a",
            _network,
            _discoveryA,
            _time,
            _log,
            AbortToken,
            configure: configure
        );
    }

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
        await _AdvanceUntilAsync(discoveryRead, "the reader should refresh discovery");
    }

    private async Task _AdvanceUntilAsync(Task signal, string because)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(AbortToken);
        timeout.CancelAfter(_WaitTimeout);

        while (!signal.IsCompleted && !timeout.IsCancellationRequested)
        {
            if (_network.InFlight == 0)
            {
                _time.Advance(PeerChangeReader.PollInterval);
            }

            await Task.Run(static () => { }, AbortToken);
        }

        signal.IsCompleted.Should().BeTrue(because);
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
