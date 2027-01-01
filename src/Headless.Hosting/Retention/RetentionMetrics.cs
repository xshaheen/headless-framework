// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace Headless.Hosting;

/// <summary>
/// Zero-PII OpenTelemetry metrics for <see cref="IRetentionRunner"/> and retention drain passes.
/// </summary>
internal sealed class RetentionMetrics
{
    internal const string DeletedName = "headless.retention.deleted";
    internal const string PartitionsDroppedName = "headless.retention.partitions.dropped";
    internal const string DurationName = "headless.retention.duration";
    internal const string FailuresName = "headless.retention.failures";

    internal const string TagTarget = "headless.retention.target";
    internal const string TagOutcome = "headless.retention.outcome";

    internal const string OutcomeSucceeded = "succeeded";
    internal const string OutcomeFailed = "failed";

    private readonly Counter<long> _deleted;
    private readonly Counter<long> _partitionsDropped;
    private readonly Histogram<double> _duration;
    private readonly Counter<long> _failures;

    public RetentionMetrics(IMeterFactory? meterFactory = null)
    {
#pragma warning disable CA2000 // IMeterFactory owns the meter it creates; DefaultMeter is process-scoped fallback.
        var meter = meterFactory is not null
            ? meterFactory.Create(RetentionDiagnostics.MeterName)
            : RetentionDiagnostics.DefaultMeter;
#pragma warning restore CA2000

        _deleted = meter.CreateCounter<long>(
            DeletedName,
            unit: "{row}",
            description: "Operational rows deleted by retention passes."
        );

        _partitionsDropped = meter.CreateCounter<long>(
            PartitionsDroppedName,
            unit: "{partition}",
            description: "Whole table partitions dropped by retention passes."
        );

        _duration = meter.CreateHistogram<double>(
            DurationName,
            unit: "ms",
            description: "Duration of one retention target pass."
        );

        _failures = meter.CreateCounter<long>(
            FailuresName,
            unit: "{run}",
            description: "Retention target passes that ended with an unhandled failure."
        );
    }

    public void RecordCompleted(string targetName, int deletedCount, int droppedPartitionCount, TimeSpan duration)
    {
        if (deletedCount > 0 && _deleted.Enabled)
        {
            _deleted.Add(deletedCount, new KeyValuePair<string, object?>(TagTarget, targetName));
        }

        if (droppedPartitionCount > 0 && _partitionsDropped.Enabled)
        {
            _partitionsDropped.Add(droppedPartitionCount, new KeyValuePair<string, object?>(TagTarget, targetName));
        }

        if (_duration.Enabled)
        {
            var tags = new TagList { { TagTarget, targetName }, { TagOutcome, OutcomeSucceeded } };
            _duration.Record(duration.TotalMilliseconds, tags);
        }
    }

    public void RecordFailed(string targetName, TimeSpan duration)
    {
        if (_failures.Enabled)
        {
            _failures.Add(1, new KeyValuePair<string, object?>(TagTarget, targetName));
        }

        if (_duration.Enabled)
        {
            var tags = new TagList { { TagTarget, targetName }, { TagOutcome, OutcomeFailed } };
            _duration.Record(duration.TotalMilliseconds, tags);
        }
    }
}
