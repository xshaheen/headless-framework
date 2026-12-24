// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.Cloudflare;

namespace OpenTelemetry.Trace;

/// <summary>
/// OpenTelemetry tracing registration for the Cloudflare proxy. Lives in the <c>OpenTelemetry.Trace</c> namespace so it
/// surfaces next to the provider builder without an extra <c>using Headless.Cloudflare</c> import.
/// </summary>
[PublicAPI]
public static class HeadlessCloudflareTracingExtensions
{
    /// <summary>
    /// Copies the <see cref="CloudflareTelemetry.RayIdTag"/> and <see cref="CloudflareTelemetry.ColoTag"/> tags that
    /// <c>UseCloudflareProxy()</c> writes on the request span to every span that starts under it in the same process.
    /// </summary>
    /// <param name="builder">The <see cref="TracerProviderBuilder"/> being configured.</param>
    /// <returns>The same <paramref name="builder"/> for chaining.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="builder"/> is <see langword="null"/>.</exception>
    public static TracerProviderBuilder AddCloudflareInstrumentation(this TracerProviderBuilder builder)
    {
        Argument.IsNotNull(builder);

        // The factory overload hands the processor to the tracer provider, which disposes it on shutdown.
        return builder.AddProcessor(static _ => new CloudflareActivityProcessor());
    }
}
