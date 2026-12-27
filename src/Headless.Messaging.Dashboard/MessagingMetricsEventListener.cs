// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Diagnostics.Tracing;

namespace Headless.Messaging.Dashboard;

/// <summary>Keeps the last <see cref="HistorySize"/> seconds of this host's messaging counters for the dashboard.</summary>
/// <param name="timeProvider">Labels the series; the counters themselves arrive once per real second.</param>
/// <param name="subscribe">
/// <see langword="false"/> measures nothing, so a test can read the state before the first counter arrives.
/// </param>
internal sealed class MessagingMetricsEventListener(TimeProvider? timeProvider = null, bool subscribe = true)
    : EventListener
{
    public const int HistorySize = 300;

    // The EventListener constructor calls OnEventSourceCreated for each source that already exists, so everything that
    // callback reads must be set by an initializer: initializers run before the base constructor, a body after it.
    private readonly Lock _lock = new();
    private readonly bool _subscribe = subscribe;
    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;
    private readonly CircularBuffer<int?> _publishedPerSec = _Unmeasured();
    private readonly CircularBuffer<int?> _invokeSubscriberPerSec = _Unmeasured();
    private readonly CircularBuffer<int?> _invokeSubscriberElapsedMs = _Unmeasured();

    /// <summary>Returns the consumed-per-second values of the last <paramref name="seconds"/> seconds, oldest first.</summary>
    public IReadOnlyList<int?> LastSeconds(int seconds)
    {
        int?[] values;

        lock (_lock)
        {
            values = [.. _invokeSubscriberPerSec];
        }

        return values[Math.Max(0, values.Length - seconds)..];
    }

    /// <summary>
    /// Returns the last <see cref="HistorySize"/> seconds as Unix seconds and the value of each series in each,
    /// <see langword="null"/> for a second the listener did not measure.
    /// </summary>
    public (long[] Seconds, int?[] Published, int?[] Consumed, int?[] ConsumeElapsedMs) GetSeries()
    {
        var end = _timeProvider.GetUtcNow().ToUnixTimeSeconds();
        var seconds = new long[HistorySize];

        for (var i = 0; i < HistorySize; i++)
        {
            seconds[i] = end - HistorySize + i;
        }

        lock (_lock)
        {
            return (
                seconds,
                _publishedPerSec.ToArray(),
                _invokeSubscriberPerSec.ToArray(),
                _invokeSubscriberElapsedMs.ToArray()
            );
        }
    }

    protected override void OnEventSourceCreated(EventSource source)
    {
        if (
            !_subscribe
            || !source.Name.Equals(MessageDiagnosticListenerNames.MetricListenerName, StringComparison.Ordinal)
        )
        {
            return;
        }

        EnableEvents(
            source,
            EventLevel.LogAlways,
            EventKeywords.All,
            new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                //report interval
                ["EventCounterIntervalSec"] = "1",
            }
        );
    }

    protected override void OnEventWritten(EventWrittenEventArgs eventData)
    {
        // The runtime sends counters as self-describing events, which reach every listener in the process once any one of
        // them enables the source, so not subscribing is not enough to receive none.
        if (
            !_subscribe
            || !string.Equals(
                eventData.EventSource.Name,
                MessageDiagnosticListenerNames.MetricListenerName,
                StringComparison.Ordinal
            )
            || !string.Equals(eventData.EventName, "EventCounters", StringComparison.Ordinal)
            || eventData.Payload is not [IDictionary<string, object> payload, ..]
            || !payload.TryGetValue("Name", out var nameObj)
            || nameObj is not string name
        )
        {
            return;
        }

        if (string.Equals(name, MessageDiagnosticListenerNames.PublishedPerSec, StringComparison.Ordinal))
        {
            if (payload.TryGetValue("Increment", out var increment))
            {
                var value = Convert.ToInt32(increment, CultureInfo.InvariantCulture);

                lock (_lock)
                {
                    _publishedPerSec.Add(value);
                }
            }
        }
        else if (string.Equals(name, MessageDiagnosticListenerNames.InvokeSubscriberPerSec, StringComparison.Ordinal))
        {
            if (payload.TryGetValue("Increment", out var increment))
            {
                var value = Convert.ToInt32(increment, CultureInfo.InvariantCulture);

                lock (_lock)
                {
                    _invokeSubscriberPerSec.Add(value);
                }
            }
        }
        else if (
            string.Equals(name, MessageDiagnosticListenerNames.InvokeSubscriberElapsedMs, StringComparison.Ordinal)
        )
        {
            if (payload.TryGetValue("Count", out var countObj) && payload.TryGetValue("Mean", out var meanObj))
            {
                var count = Convert.ToInt32(countObj, CultureInfo.InvariantCulture);
                int? value = count == 0 ? null : Convert.ToInt32(meanObj, CultureInfo.InvariantCulture);

                lock (_lock)
                {
                    _invokeSubscriberElapsedMs.Add(value);
                }
            }
        }
    }

    // The seconds before the listener started were never measured, so they read as no value, not as zero: a chart of a
    // node that just started must not show five minutes of idle throughput it never saw.
    private static CircularBuffer<int?> _Unmeasured()
    {
        var buffer = new CircularBuffer<int?>(HistorySize);

        for (var i = 0; i < HistorySize; i++)
        {
            buffer.Add(null);
        }

        return buffer;
    }
}
