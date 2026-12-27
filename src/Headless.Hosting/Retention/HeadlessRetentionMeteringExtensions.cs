// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.Hosting;

namespace OpenTelemetry.Metrics;

/// <summary>
/// OpenTelemetry metrics registration for unified operational retention. Lives in <c>OpenTelemetry.Metrics</c> so it
/// surfaces next to the provider builder without an extra import.
/// </summary>
[PublicAPI]
public static class HeadlessRetentionMeteringExtensions
{
    /// <summary>
    /// Enables unified retention metrics by subscribing to the <see cref="RetentionDiagnostics.MeterName"/> meter.
    /// </summary>
    /// <param name="builder">The <see cref="MeterProviderBuilder"/> being configured.</param>
    /// <returns>The same <paramref name="builder"/> for chaining.</returns>
    public static MeterProviderBuilder AddRetentionInstrumentation(this MeterProviderBuilder builder)
    {
        Argument.IsNotNull(builder);

        return builder.AddMeter(RetentionDiagnostics.MeterName);
    }
}
