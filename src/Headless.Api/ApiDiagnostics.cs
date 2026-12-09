// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Api;

/// <summary>
/// Names the <see cref="System.Diagnostics.Metrics.Meter"/> of the API building blocks (<c>Headless.Api</c>): the
/// requests the authorization middleware denies. Consumers subscribe via <see cref="MeterName"/> (<c>AddMeter</c>) or
/// the typed <c>AddApiInstrumentation()</c> extension on the OpenTelemetry meter provider builder; nothing is recorded
/// until something subscribes.
/// </summary>
/// <remarks>
/// No measurement carries a user id, a tenant id, a request path, or a resource key. The policy tag holds the named
/// policies an endpoint declares, so its values are as few as the policies and permissions the application defines.
/// </remarks>
[PublicAPI]
public static class ApiDiagnostics
{
    /// <summary>The full meter name used by the API building blocks' metrics (<c>Headless.Api</c>).</summary>
    public const string MeterName = HeadlessDiagnostics.Prefix + "Api";
}
