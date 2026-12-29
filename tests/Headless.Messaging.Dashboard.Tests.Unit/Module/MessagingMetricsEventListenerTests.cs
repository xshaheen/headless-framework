// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Diagnostics.Tracing;
using Headless.Messaging;
using Headless.Messaging.Dashboard;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;

namespace Tests.Module;

public sealed class MessagingMetricsEventListenerTests : TestBase
{
    private const int _Published = 987_654;

    [Fact]
    public void should_measure_a_source_that_exists_before_the_listener_by_default()
    {
        // given: the base constructor reports this source before the listener's own constructor finishes
        using var source = new EventSource(MessageDiagnosticListenerNames.MetricListenerName);
        using var services = new ServiceCollection()
            .AddSingleton<MessagingMetricsEventListener>()
            .BuildServiceProvider();
        var listener = services.GetRequiredService<MessagingMetricsEventListener>();

        // when
        _WritePublishedCounter(source);

        // then: contains, because the counters of a host in a parallel test reach this listener too
        listener.GetSeries().Published.Should().Contain(_Published);
    }

    [Fact]
    public void should_measure_nothing_when_it_does_not_subscribe()
    {
        // given: another listener enables the source, which then sends its counters to every listener in the process
        using var source = new EventSource(MessageDiagnosticListenerNames.MetricListenerName);
        using var subscribed = new MessagingMetricsEventListener();
        using var listener = new MessagingMetricsEventListener(subscribe: false);

        // when
        _WritePublishedCounter(source);

        // then
        subscribed.GetSeries().Published.Should().Contain(_Published);
        listener.GetSeries().Published.Should().OnlyContain(value => value == null);
    }

    [Fact]
    public void should_record_zero_for_sub_half_millisecond_latency_and_null_only_when_count_is_zero()
    {
        // given
        using var source = new EventSource(MessageDiagnosticListenerNames.MetricListenerName);
        using var listener = new MessagingMetricsEventListener();

        // when: first an unmeasured interval (Count = 0), then a fast measured interval (Mean = 0.2 ms, Count = 5)
        _WriteElapsedCounter(source, mean: 0.0, count: 0);
        var afterEmpty = listener.GetSeries().ConsumeElapsedMs;
        _WriteElapsedCounter(source, mean: 0.2, count: 5);
        var afterFast = listener.GetSeries().ConsumeElapsedMs;

        // then: check the series rather than [^1], because parallel host ticks can append after our sample
        afterEmpty.Should().OnlyContain(value => value == null);
        afterFast.Should().Contain(0);
    }

    [Fact]
    public void should_ignore_events_from_other_sources_or_without_counter_payload()
    {
        // given
        using var other = new EventSource("Tests.Foreign.Metrics.Source");
        using var listener = new MessagingMetricsEventListener();
        listener.EnableEvents(other, EventLevel.LogAlways);

        // when
        var act = () =>
        {
            _WritePublishedCounter(other, 424_242);
            other.Write("CustomEvent", new { Value = 1 });
        };

        // then
        act.Should().NotThrow();
        listener.GetSeries().Published.Should().NotContain(424_242);
    }

    [Fact]
    public async Task should_preserve_monotonic_snapshots_under_concurrent_writes_and_reads()
    {
        // given: a dedicated source writing monotonically increasing counter values while HTTP readers snapshot
        using var source = new EventSource(MessageDiagnosticListenerNames.MetricListenerName);
        using var listener = new MessagingMetricsEventListener();
        const int baseValue = 10_000_000;
        const int writes = 15_000;
        using var done = new CancellationTokenSource();

        // when
        var writer = Task.Run(
            () =>
            {
                for (var i = 1; i <= writes; i++)
                {
                    _WritePublishedCounter(source, baseValue + i);
                }
            },
            AbortToken
        );

        var reader = Task.Run(
            () =>
            {
                while (!done.IsCancellationRequested)
                {
                    var snapshot = listener.GetSeries().Published;
                    int? previous = null;

                    foreach (var sample in snapshot)
                    {
                        if (sample is >= baseValue)
                        {
                            if (previous is not null)
                            {
                                sample.Value.Should().BeGreaterThan(previous.Value);
                            }

                            previous = sample.Value;
                        }
                    }
                }
            },
            AbortToken
        );

        await writer;
        await done.CancelAsync();
        await reader;
    }

    // The payload the runtime sends for a counter; the listener reads its values by key.
    private static void _WritePublishedCounter(EventSource source, int value = _Published) =>
        source.Write(
            "EventCounters",
            new
            {
                Payload = new
                {
                    Name = MessageDiagnosticListenerNames.PublishedPerSec,
                    DisplayName = "published",
                    DisplayRateTimeScale = "00:00:01",
                    Increment = (double)value,
                },
            }
        );

    private static void _WriteElapsedCounter(EventSource source, double mean, int count) =>
        source.Write(
            "EventCounters",
            new
            {
                Payload = new
                {
                    Name = MessageDiagnosticListenerNames.InvokeSubscriberElapsedMs,
                    DisplayName = "elapsed",
                    Mean = mean,
                    StandardDeviation = 0.0,
                    Count = count,
                    Min = mean,
                    Max = mean,
                    IntervalSec = 1.0f,
                },
            }
        );
}
