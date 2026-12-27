// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using Headless.Checks;

namespace Headless.Testing;

/// <summary>
/// Records the stopped spans and meter measurements one named source emits, through BCL
/// <see cref="ActivityListener"/> and <see cref="MeterListener"/>, so a test can assert on telemetry without an
/// OpenTelemetry pipeline. Both queues are thread-safe: the listeners are process-global and their callbacks run
/// concurrently when tests running in parallel emit through the same source. A recorder made by the constructor
/// matches the source and meter by name only, so it also receives other tests' telemetry for that name — filter
/// assertions by a tag unique to the test, or run the test class in a collection with parallelization disabled. To
/// count only the measurements of one host, create the recorder with <see cref="ForMeterFactory" /> instead.
/// </summary>
public sealed class TelemetryRecorder : IDisposable
{
    private readonly string _sourceName;
    private readonly ActivityListener? _activityListener;
    private readonly MeterListener? _meterListener;
    private readonly ConcurrentQueue<Activity> _activities = new();
    private readonly ConcurrentQueue<Measurement> _measurements = new();

    /// <summary>
    /// Starts listening to the source (and same-named meter) <paramref name="sourceName" />. Only stopped activities
    /// are captured; use <paramref name="spans" /> and <paramref name="metrics" /> to subscribe to one signal only.
    /// </summary>
    /// <param name="sourceName">The activity source and meter name to record.</param>
    /// <param name="spans">Whether to record stopped activities.</param>
    /// <param name="metrics">Whether to record measurements.</param>
    /// <exception cref="ArgumentNullException"><paramref name="sourceName" /> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="sourceName" /> is empty or white space.</exception>
    public TelemetryRecorder(string sourceName, bool spans = true, bool metrics = true)
        : this(sourceName, spans, metrics, meterScope: null) { }

    private TelemetryRecorder(string sourceName, bool spans, bool metrics, IMeterFactory? meterScope)
    {
        _sourceName = Argument.IsNotNullOrWhiteSpace(sourceName);

        if (spans)
        {
            _activityListener = new ActivityListener
            {
                ShouldListenTo = source => string.Equals(source.Name, _sourceName, StringComparison.Ordinal),
                Sample = static (ref _) => ActivitySamplingResult.AllDataAndRecorded,
                SampleUsingParentId = static (ref _) => ActivitySamplingResult.AllDataAndRecorded,
                ActivityStopped = _activities.Enqueue,
            };
            ActivitySource.AddActivityListener(_activityListener);
        }

        if (metrics)
        {
            _meterListener = new MeterListener
            {
                InstrumentPublished = (instrument, listener) =>
                {
                    // A meter an IMeterFactory creates carries that factory as its Scope, which is what tells one
                    // host's meter apart from another host's, or a test's own, meter of the same name.
                    if (
                        string.Equals(instrument.Meter.Name, _sourceName, StringComparison.Ordinal)
                        && (meterScope is null || ReferenceEquals(instrument.Meter.Scope, meterScope))
                    )
                    {
                        listener.EnableMeasurementEvents(instrument);
                    }
                },
            };
            // Every value type an instrument may carry, so no matching measurement is dropped silently.
            _meterListener.SetMeasurementEventCallback<byte>((i, v, t, _) => _Record(i, v, t));
            _meterListener.SetMeasurementEventCallback<short>((i, v, t, _) => _Record(i, v, t));
            _meterListener.SetMeasurementEventCallback<int>((i, v, t, _) => _Record(i, v, t));
            _meterListener.SetMeasurementEventCallback<long>((i, v, t, _) => _Record(i, v, t));
            _meterListener.SetMeasurementEventCallback<float>((i, v, t, _) => _Record(i, v, t));
            _meterListener.SetMeasurementEventCallback<double>((i, v, t, _) => _Record(i, v, t));
            _meterListener.SetMeasurementEventCallback<decimal>((i, v, t, _) => _Record(i, (double)v, t));
            _meterListener.Start();
        }
    }

    /// <summary>
    /// Starts recording the measurements of the meter named <paramref name="meterName" /> that
    /// <paramref name="meterFactory" /> created, such as one host's <see cref="IMeterFactory" />. A same-named meter
    /// another factory created, or one constructed directly with <c>new Meter(...)</c>, is not recorded, so tests
    /// running in parallel and other hosts in the process do not add to this recorder's measurements. Spans are not
    /// recorded, because an <see cref="ActivitySource" /> carries no owning host: <see cref="Activities" /> stays empty.
    /// </summary>
    /// <param name="meterFactory">The factory whose meters to record, usually the host's registered one.</param>
    /// <param name="meterName">The name of the meter to record.</param>
    /// <returns>A recorder that is already listening. Dispose it to stop.</returns>
    /// <exception cref="ArgumentNullException">
    /// <paramref name="meterFactory" /> or <paramref name="meterName" /> is null.
    /// </exception>
    /// <exception cref="ArgumentException"><paramref name="meterName" /> is empty or white space.</exception>
    public static TelemetryRecorder ForMeterFactory(IMeterFactory meterFactory, string meterName)
    {
        Argument.IsNotNull(meterFactory);
        Argument.IsNotNullOrWhiteSpace(meterName);

        return new TelemetryRecorder(meterName, spans: false, metrics: true, meterFactory);
    }

    /// <summary>The activities this recorder has watched stop, oldest first. Safe to read while other threads record.</summary>
    public IReadOnlyList<Activity> Activities => [.. _activities];

    /// <summary>The measurements this recorder has captured, oldest first. Safe to read while other threads record.</summary>
    public IReadOnlyList<Measurement> Measurements => [.. _measurements];

    /// <summary>
    /// Appends one reading of each subscribed observable instrument, including gauges.
    /// Does nothing when metrics are disabled.
    /// </summary>
    /// <exception cref="AggregateException">One or more observation callbacks failed.</exception>
    public void Observe() => _meterListener?.RecordObservableInstruments();

    /// <summary>
    /// Discards captured activities and measurements without unsubscribing or resetting the instruments.
    /// Finish the previous phase's work first because concurrent callbacks can still append samples.
    /// </summary>
    public void Clear()
    {
        _activities.Clear();
        _measurements.Clear();
    }

    /// <summary>The captured measurements of <paramref name="instrument" /> only, oldest first.</summary>
    /// <param name="instrument">The instrument name to filter by.</param>
    /// <exception cref="ArgumentNullException"><paramref name="instrument" /> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="instrument" /> is empty or white space.</exception>
    public IReadOnlyList<Measurement> Of(string instrument)
    {
        Argument.IsNotNullOrWhiteSpace(instrument);

        return [.. _measurements.Where(m => string.Equals(m.Instrument, instrument, StringComparison.Ordinal))];
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _activityListener?.Dispose();
        _meterListener?.Dispose();
    }

    private void _Record(Instrument instrument, double value, ReadOnlySpan<KeyValuePair<string, object?>> tags)
    {
        KeyValuePair<string, object?>[] rawTags = [.. tags];
        var copy = new Dictionary<string, object?>(StringComparer.Ordinal);

        foreach (var tag in rawTags)
        {
            if (tag.Key is not null)
            {
                copy[tag.Key] = tag.Value;
            }
        }

        _measurements.Enqueue(new Measurement(instrument.Name, instrument.Unit, value, copy) { RawTags = rawTags });
    }

    /// <summary>One captured measurement: the instrument that recorded it and the value with its tags.</summary>
    /// <param name="Instrument">The instrument name that recorded the measurement.</param>
    /// <param name="Unit">The instrument's unit of measurement, if it declared one.</param>
    /// <param name="Value">
    /// The recorded value as a <see cref="double" />. Every instrument value type is recorded: <see cref="byte" />,
    /// <see cref="short" />, <see cref="int" />, <see cref="float" />, and <see cref="double" /> convert exactly, a
    /// <see cref="long" /> beyond 2^53 and a <see cref="decimal" /> with more than about 15 significant digits are
    /// rounded to the nearest <see cref="double" />.
    /// </param>
    /// <param name="Tags">The measurement's non-null-keyed tags, keyed by tag name (last value wins on duplicate keys).</param>
    public sealed record Measurement(
        string Instrument,
        string? Unit,
        double Value,
        IReadOnlyDictionary<string, object?> Tags
    )
    {
        /// <summary>All tag key-value pairs emitted with the measurement in emission order, including duplicate or null keys.</summary>
        public IReadOnlyList<KeyValuePair<string, object?>> RawTags { get; init; } = [];
    }
}
