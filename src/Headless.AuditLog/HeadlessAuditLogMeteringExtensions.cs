// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.AuditLog;
using Headless.Checks;

namespace OpenTelemetry.Metrics;

/// <summary>
/// OpenTelemetry metrics registration for the audit log. Lives in the <c>OpenTelemetry.Metrics</c> namespace so it
/// surfaces next to the provider builder without an extra import; only <c>OpenTelemetry.Api</c> surface is used (no SDK
/// dependency).
/// </summary>
[PublicAPI]
public static class HeadlessAuditLogMeteringExtensions
{
    /// <summary>
    /// Enables the audit log's metrics by subscribing to the <see cref="AuditLogDiagnostics.MeterName" /> meter.
    /// </summary>
    /// <param name="builder">The <see cref="MeterProviderBuilder" /> being configured.</param>
    /// <returns>The same <paramref name="builder" /> for chaining.</returns>
    public static MeterProviderBuilder AddAuditLogInstrumentation(this MeterProviderBuilder builder)
    {
        Argument.IsNotNull(builder);

        return builder.AddMeter(AuditLogDiagnostics.MeterName);
    }
}
