// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using Headless.AuditLog;

namespace Tests.Fixture;

/// <summary>
/// Records the rows-written measurements of the audit-log meter that one <see cref="IMeterFactory"/> created. A
/// <see cref="MeterListener"/> hears every meter in the process, so filtering on the factory keeps out the
/// measurements of the tests that run in parallel.
/// </summary>
public sealed class AuditLogMeterCapture : IDisposable
{
    public const string RowsWritten = "headless.audit_log.rows.written";
    public const string StorageTag = "headless.audit_log.storage";

    private readonly MeterListener _listener = new();
    private readonly ConcurrentQueue<(long Value, string? Storage)> _measurements = new();

    public AuditLogMeterCapture(IMeterFactory meterFactory)
    {
        _listener.InstrumentPublished = (instrument, listener) =>
        {
            if (
                ReferenceEquals(instrument.Meter.Scope, meterFactory)
                && string.Equals(instrument.Meter.Name, AuditLogDiagnostics.MeterName, StringComparison.Ordinal)
                && string.Equals(instrument.Name, RowsWritten, StringComparison.Ordinal)
            )
            {
                listener.EnableMeasurementEvents(instrument);
            }
        };
        _listener.SetMeasurementEventCallback<long>(
            (_, value, tags, _) =>
            {
                string? storage = null;

                foreach (var tag in tags)
                {
                    if (string.Equals(tag.Key, StorageTag, StringComparison.Ordinal))
                    {
                        storage = tag.Value as string;
                    }
                }

                _measurements.Enqueue((value, storage));
            }
        );
        _listener.Start();
    }

    /// <summary>The rows counted, summed over every measurement.</summary>
    public long Total => _measurements.Sum(static m => m.Value);

    /// <summary>The storage tag of every measurement.</summary>
    public IReadOnlyList<string?> Storages => [.. _measurements.Select(static m => m.Storage)];

    public void Dispose()
    {
        _listener.Dispose();
    }
}
