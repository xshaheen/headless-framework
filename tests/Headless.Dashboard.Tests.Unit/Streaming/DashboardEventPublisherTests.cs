// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Dashboard;
using Headless.Testing.Tests;
using Microsoft.Extensions.Time.Testing;

namespace Tests.Streaming;

/// <summary>
/// Atomicity of stale and unavailable transitions in <see cref="DashboardEventPublisher"/> against the event ring.
/// </summary>
public sealed class DashboardEventPublisherTests : TestBase
{
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 11, 5, 9, 0, 0, TimeSpan.Zero));

    [Fact]
    public async Task should_keep_ring_node_stale_order_matching_health_under_concurrent_reports()
    {
        var buffer = new EventRingBuffer(capacity: 4096);
        using var publisher = new DashboardEventPublisher(buffer, _time);

        using var stopContention = new CancellationTokenSource();
        var contention = _ContendRingAsync(buffer, stopContention.Token);

        try
        {
            for (var i = 0; i < 250; i++)
            {
                var position = buffer.Head;
                using var gate = new Barrier(2);

                var markStale = Task.Run(
                    () =>
                    {
                        gate.SignalAndWait(AbortToken);
                        publisher.PublishNodeStale("diag", "node-a", stale: true);
                    },
                    AbortToken
                );
                var markFresh = Task.Run(
                    () =>
                    {
                        gate.SignalAndWait(AbortToken);
                        publisher.PublishNodeStale("diag", "node-a", stale: false);
                    },
                    AbortToken
                );

                await Task.WhenAll(markStale, markFresh);

                var read = buffer.ReadAfter(position, maxCount: 64);
                var lastEvent = read.Events.LastOrDefault(e => e.Type == StreamEventType.NodeStale);

                if (lastEvent is not null)
                {
                    var healthStale = publisher.Health().StaleNodes.Contains(("diag", "node-a"));
                    lastEvent.Stale.Should().Be(healthStale, "iteration {0}", i);
                }

                publisher.PublishNodeStale("diag", "node-a", stale: false);
            }
        }
        finally
        {
            await stopContention.CancelAsync();
            await contention;
        }
    }

    [Fact]
    public async Task should_keep_ring_module_stale_order_matching_health_under_concurrent_reports()
    {
        var buffer = new EventRingBuffer(capacity: 4096);
        using var publisher = new DashboardEventPublisher(buffer, _time);

        using var stopContention = new CancellationTokenSource();
        var contention = _ContendRingAsync(buffer, stopContention.Token);

        try
        {
            for (var i = 0; i < 250; i++)
            {
                var position = buffer.Head;
                using var gate = new Barrier(2);

                var markStale = Task.Run(
                    () =>
                    {
                        gate.SignalAndWait(AbortToken);
                        publisher.ReportStale("diag", stale: true);
                    },
                    AbortToken
                );
                var markFresh = Task.Run(
                    () =>
                    {
                        gate.SignalAndWait(AbortToken);
                        publisher.ReportStale("diag", stale: false);
                    },
                    AbortToken
                );

                await Task.WhenAll(markStale, markFresh);

                var read = buffer.ReadAfter(position, maxCount: 64);
                var lastEvent = read.Events.LastOrDefault(e => e.Type == StreamEventType.ModuleStale);

                lastEvent.Should().NotBeNull();
                lastEvent!.Stale.Should().Be(publisher.IsStale("diag"), "iteration {0}", i);
            }
        }
        finally
        {
            await stopContention.CancelAsync();
            await contention;
        }
    }

    [Fact]
    public async Task should_keep_ring_unavailable_order_matching_health_under_concurrent_reports()
    {
        var buffer = new EventRingBuffer(capacity: 4096);
        using var publisher = new DashboardEventPublisher(buffer, _time);
        string[] partial = ["store-2"];

        using var stopContention = new CancellationTokenSource();
        var contention = _ContendRingAsync(buffer, stopContention.Token);

        try
        {
            for (var i = 0; i < 250; i++)
            {
                var position = buffer.Head;
                using var gate = new Barrier(2);

                var reportPartial = Task.Run(
                    () =>
                    {
                        gate.SignalAndWait(AbortToken);
                        publisher.ReportUnavailable("diag", partial);
                    },
                    AbortToken
                );
                var reportRecovered = Task.Run(
                    () =>
                    {
                        gate.SignalAndWait(AbortToken);
                        publisher.ReportUnavailable("diag", []);
                    },
                    AbortToken
                );

                await Task.WhenAll(reportPartial, reportRecovered);

                var read = buffer.ReadAfter(position, maxCount: 64);
                var lastEvent = read.Events.LastOrDefault(e => e.Type == StreamEventType.ModuleStale);

                if (lastEvent is not null)
                {
                    var healthUnavailable = publisher
                        .Health()
                        .Modules.FirstOrDefault(m => string.Equals(m.ModuleId, "diag", StringComparison.Ordinal))
                        ?.Unavailable;
                    if (healthUnavailable is null)
                    {
                        lastEvent.Unavailable.Should().BeNull("iteration {0}", i);
                    }
                    else
                    {
                        lastEvent.Unavailable.Should().Equal(healthUnavailable, "iteration {0}", i);
                    }
                }

                publisher.ReportUnavailable("diag", []);
            }
        }
        finally
        {
            await stopContention.CancelAsync();
            await contention;
        }
    }

    // Holds the ring buffer lock in short bursts so an append made outside the publisher's lock can reorder against a
    // second writer that already mutated the publisher's state.
    private static Task _ContendRingAsync(EventRingBuffer buffer, CancellationToken cancellationToken)
    {
        return Task.Run(
            () =>
            {
                while (!cancellationToken.IsCancellationRequested)
                {
                    var from = Math.Max(0, buffer.Head - 64);
                    _ = buffer.ReadAfter(from, maxCount: 64);
                    Thread.Yield();
                }
            },
            CancellationToken.None
        );
    }
}
