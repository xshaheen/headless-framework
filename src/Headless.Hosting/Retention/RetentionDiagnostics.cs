// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Diagnostics.Metrics;

namespace Headless.Hosting;

/// <summary>
/// Names the OpenTelemetry <see cref="Meter"/> of the unified retention runner (<c>Headless.Retention</c>):
/// <c>headless.retention.deleted</c> (rows deleted), <c>headless.retention.partitions.dropped</c> (whole table
/// partitions dropped), <c>headless.retention.duration</c> (ms), and <c>headless.retention.failures</c> (failed runs),
/// tagged only with low-cardinality target name and outcome.
/// Subscribe via <see cref="MeterName"/> or <c>AddRetentionInstrumentation()</c>.
/// </summary>
public static class RetentionDiagnostics
{
    /// <summary>The meter name emitted by the unified retention runner (<c>Headless.Retention</c>).</summary>
    public const string MeterName = HeadlessDiagnostics.Prefix + "Retention";

    /// <summary>Fallback process meter used only when no <see cref="IMeterFactory"/> is registered.</summary>
    internal static readonly Meter DefaultMeter = HeadlessDiagnostics.CreateMeter("Retention");
}
