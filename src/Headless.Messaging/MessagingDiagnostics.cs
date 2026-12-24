// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace Headless.Messaging;

/// <summary>
/// Names the shared activity source and each host's messaging meter. Consumers subscribe via
/// <see cref="SourceName"/> (<c>AddSource</c>/<c>AddMeter</c>) or the typed <c>AddMessagingInstrumentation()</c>
/// extensions on the OpenTelemetry provider builders.
/// </summary>
/// <remarks>
/// Spans, metrics, and their standard attributes follow the OpenTelemetry messaging semantic conventions
/// (<c>messaging.client.sent.messages</c>, <c>messaging.client.operation.duration</c>, <c>messaging.process.duration</c>,
/// <c>messaging.operation.name</c>, <c>messaging.operation.type</c>, …); instruments and attributes the conventions do
/// not define use the bespoke <c>headless.messaging.*</c> namespace (see <see cref="MessagingTags"/>). Only the
/// Meter/ActivitySource itself carries the framework name <c>Headless.Messaging</c>.
/// </remarks>
[PublicAPI]
public static class MessagingDiagnostics
{
    /// <summary>The full activity-source / meter name used by the messaging subsystem (<c>Headless.Messaging</c>).</summary>
    public const string SourceName = HeadlessDiagnostics.Prefix + "Messaging";

    /// <summary>Shared <see cref="ActivitySource"/> for messaging traces.</summary>
    internal static readonly ActivitySource ActivitySource = HeadlessDiagnostics.CreateActivitySource("Messaging");

    private static readonly Lazy<Meter> _Fallback = new(() => HeadlessDiagnostics.CreateMeter("Messaging"));

    /// <summary>Gets the process-wide fallback meter for transports running outside a host.</summary>
    /// <remarks>
    /// In a host, use <see cref="MeterFor"/> so listeners can isolate the transport's instruments by factory.
    /// </remarks>
    public static Meter Meter => _Fallback.Value;

    /// <summary>Gets the versioned messaging meter for a transport's broker-specific instruments.</summary>
    /// <param name="factory">The host's factory, or null for the process-wide fallback.</param>
    /// <returns>The shared meter. Its owner disposes it with the host.</returns>
    public static Meter MeterFor(IMeterFactory? factory) =>
        factory?.Create(SourceName, ActivitySource.Version) ?? Meter;

    /// <summary>
    /// Starts a new <see cref="Activity"/> with the given <paramref name="name"/> and
    /// <paramref name="parentContext"/> if a listener is attached; otherwise returns <see langword="null"/>.
    /// </summary>
    /// <param name="name">The activity operation name (for example <c>message.publish</c>).</param>
    /// <param name="kind">The activity kind.</param>
    /// <param name="parentContext">The parent trace context, or <see langword="default"/> for a root span.</param>
    /// <returns>The started activity, or <see langword="null"/> when no listener is subscribed.</returns>
    internal static Activity? Start(string name, ActivityKind kind, ActivityContext parentContext)
    {
        return ActivitySource.StartActivity(name, kind, parentContext);
    }
}
