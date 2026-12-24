// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using Headless.Tus;

namespace Tests;

/// <summary>One measurement of the tus meter, with its tags.</summary>
internal sealed record TusMeasurement(string Instrument, double Value, IReadOnlyDictionary<string, object?> Tags)
{
    public object? Tag(string key)
    {
        return Tags.GetValueOrDefault(key);
    }
}

/// <summary>
/// Records the measurements of the tus meter that one <see cref="IMeterFactory"/> created. A
/// <see cref="MeterListener"/> hears every meter in the process, so filtering on the factory keeps out the
/// measurements of the tests that run in parallel.
/// </summary>
internal sealed class TusMeterCapture : IDisposable
{
    private readonly MeterListener _listener = new();
    private readonly ConcurrentQueue<TusMeasurement> _measurements = new();

    public TusMeterCapture(IMeterFactory meterFactory)
    {
        _listener.InstrumentPublished = (instrument, listener) =>
        {
            if (
                ReferenceEquals(instrument.Meter.Scope, meterFactory)
                && string.Equals(instrument.Meter.Name, TusDiagnostics.MeterName, StringComparison.Ordinal)
            )
            {
                listener.EnableMeasurementEvents(instrument);
            }
        };
        _listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) => _Add(instrument, value, tags));
        _listener.SetMeasurementEventCallback<double>((instrument, value, tags, _) => _Add(instrument, value, tags));
        _listener.Start();
    }

    public IReadOnlyList<TusMeasurement> Of(string instrument)
    {
        return [.. _measurements.Where(m => string.Equals(m.Instrument, instrument, StringComparison.Ordinal))];
    }

    public double Sum(string instrument)
    {
        return Of(instrument).Sum(static m => m.Value);
    }

    public IReadOnlyList<TusMeasurement> All => [.. _measurements];

    public void Dispose()
    {
        _listener.Dispose();
    }

    private void _Add(Instrument instrument, double value, ReadOnlySpan<KeyValuePair<string, object?>> tags)
    {
        var copy = new Dictionary<string, object?>(StringComparer.Ordinal);

        foreach (var tag in tags)
        {
            copy[tag.Key] = tag.Value;
        }

        _measurements.Enqueue(new TusMeasurement(instrument.Name, value, copy));
    }
}
