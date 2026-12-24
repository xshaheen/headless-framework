// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.AuditLog;

/// <summary>
/// Names the <see cref="System.Diagnostics.Metrics.Meter"/> of the audit log (<c>Headless.AuditLog</c>): the rows each
/// storage committed. Consumers subscribe via <see cref="MeterName"/> (<c>AddMeter</c>) or the typed
/// <c>AddAuditLogInstrumentation()</c> extension on the OpenTelemetry meter provider builder; nothing is recorded until
/// something subscribes.
/// </summary>
/// <remarks>
/// No measurement carries a user id, a tenant id, an action, or an entity key: the only tag is the storage kind.
/// </remarks>
[PublicAPI]
public static class AuditLogDiagnostics
{
    /// <summary>The full meter name used by the audit log's metrics (<c>Headless.AuditLog</c>).</summary>
    public const string MeterName = HeadlessDiagnostics.Prefix + "AuditLog";
}
