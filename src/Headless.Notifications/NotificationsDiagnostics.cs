// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Notifications;

/// <summary>
/// Names the <see cref="System.Diagnostics.Metrics.Meter"/> of notification dispatch (<c>Headless.Notifications</c>):
/// send attempts, the time from dispatch to send, delivery statuses, and the sends the sweep ended. Consumers subscribe
/// via <see cref="MeterName"/> (<c>AddMeter</c>) or the typed <c>AddNotificationsInstrumentation()</c> extension on the
/// OpenTelemetry meter provider builder; nothing is recorded until something subscribes.
/// </summary>
/// <remarks>
/// No measurement carries a tenant, a recipient, an event id, or a reference. The tags are the channel, the outcome,
/// the failure kind, and the delivery status.
/// </remarks>
public static class NotificationsDiagnostics
{
    /// <summary>The full meter name used by notification metrics (<c>Headless.Notifications</c>).</summary>
    public const string MeterName = HeadlessDiagnostics.Prefix + "Notifications";
}
