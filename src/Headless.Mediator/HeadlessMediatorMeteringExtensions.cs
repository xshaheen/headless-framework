// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.Mediator;

namespace OpenTelemetry.Metrics;

/// <summary>
/// OpenTelemetry metrics registration for the mediator. Lives in the <c>OpenTelemetry.Metrics</c> namespace so it
/// surfaces next to the provider builder without an extra import; only <c>OpenTelemetry.Api</c> surface is used (no SDK
/// dependency).
/// </summary>
public static class HeadlessMediatorMeteringExtensions
{
    /// <summary>
    /// Enables the mediator's metrics by subscribing to the <see cref="MediatorDiagnostics.MeterName" /> meter.
    /// </summary>
    /// <param name="builder">The <see cref="MeterProviderBuilder" /> being configured.</param>
    /// <returns>The same <paramref name="builder" /> for chaining.</returns>
    public static MeterProviderBuilder AddMediatorInstrumentation(this MeterProviderBuilder builder)
    {
        Argument.IsNotNull(builder);

        return builder.AddMeter(MediatorDiagnostics.MeterName);
    }
}
