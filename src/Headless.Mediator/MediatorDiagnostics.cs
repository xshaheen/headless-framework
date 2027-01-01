// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Mediator;

/// <summary>
/// Names the <see cref="System.Diagnostics.Metrics.Meter"/> of the mediator (<c>Headless.Mediator</c>), which times every
/// send. Consumers subscribe via <see cref="MeterName"/> (<c>AddMeter</c>) or the typed
/// <c>AddMediatorInstrumentation()</c> extension on the OpenTelemetry meter provider builder; nothing is recorded until
/// something subscribes.
/// </summary>
/// <remarks>
/// A measurement carries the type of the request and how the send ended. It never carries a value of the request or the
/// response, a user, or a tenant.
/// </remarks>
public static class MediatorDiagnostics
{
    /// <summary>The full meter name used by the mediator's metrics (<c>Headless.Mediator</c>).</summary>
    public const string MeterName = HeadlessDiagnostics.Prefix + "Mediator";
}
