// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Tus;

/// <summary>
/// Names the <see cref="System.Diagnostics.Metrics.Meter"/> of the upload endpoints (<c>Headless.Tus</c>): the uploads
/// they create, finish, refuse, and remove, the bytes they receive, how long their requests take, and how long each
/// expired-uploads cleanup pass takes. Consumers subscribe via <see cref="MeterName"/> (<c>AddMeter</c>) or the typed
/// <c>AddTusInstrumentation()</c> extension on the OpenTelemetry meter provider builder; nothing is recorded until
/// something subscribes.
/// </summary>
/// <remarks>
/// No measurement carries a file id, an owner key, a tenant id, or a metadata value. The endpoint tag is the name an
/// endpoint was declared with, so its values are as few as the endpoints the application declares.
/// </remarks>
[PublicAPI]
public static class TusDiagnostics
{
    /// <summary>The full meter name used by the upload endpoints' metrics (<c>Headless.Tus</c>).</summary>
    public const string MeterName = HeadlessDiagnostics.Prefix + "Tus";
}
