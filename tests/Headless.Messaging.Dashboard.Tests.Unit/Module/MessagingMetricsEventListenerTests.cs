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
        listener.PublishedPerSec.ToArray().Should().Contain(_Published);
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
        subscribed.PublishedPerSec.ToArray().Should().Contain(_Published);
        listener.PublishedPerSec.ToArray().Should().OnlyContain(value => value == null);
    }

    // The payload the runtime sends for a counter; the listener reads its values by position.
    private static void _WritePublishedCounter(EventSource source) =>
        source.Write(
            "EventCounters",
            new
            {
                Payload = new
                {
                    Name = MessageDiagnosticListenerNames.PublishedPerSec,
                    DisplayName = "published",
                    DisplayRateTimeScale = "00:00:01",
                    Increment = (double)_Published,
                },
            }
        );
}
