// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace Headless.PushNotifications.WebPush;

/// <summary>
/// Centralises the <see cref="ActivitySource"/> and <see cref="Meter"/> the Web Push provider emits through.
/// Consumers subscribe via <see cref="SourceName"/> (<c>AddSource</c>/<c>AddMeter</c>); the instruments live
/// in <c>WebPushMetrics</c> and the span attribute names in <see cref="WebPushTags"/>.
/// </summary>
/// <remarks>
/// Follows the repository's native-emission OpenTelemetry convention: BCL primitives only, no OpenTelemetry
/// package dependency, and bespoke <c>headless.webpush.*</c> instrument and attribute names. Subscription
/// endpoints and keys are never attached as tags.
/// </remarks>
[PublicAPI]
public static class WebPushDiagnostics
{
    /// <summary>
    /// The full activity-source and meter name used by the Web Push provider
    /// (<c>Headless.PushNotifications.WebPush</c>).
    /// </summary>
    public const string SourceName = HeadlessDiagnostics.Prefix + "PushNotifications.WebPush";

    /// <summary>Shared <see cref="ActivitySource"/> for Web Push send traces.</summary>
    internal static readonly ActivitySource ActivitySource = HeadlessDiagnostics.CreateActivitySource(
        "PushNotifications.WebPush"
    );

    /// <summary>Shared <see cref="Meter"/> for Web Push send metrics.</summary>
    internal static readonly Meter Meter = HeadlessDiagnostics.CreateMeter("PushNotifications.WebPush");

    /// <summary>
    /// Starts a new <see cref="Activity"/> with the given <paramref name="name"/> if a listener is attached,
    /// otherwise returns <see langword="null"/>.
    /// </summary>
    internal static Activity? Start(string name, ActivityKind kind = ActivityKind.Client)
    {
        return ActivitySource.StartActivity(name, kind, default(ActivityContext));
    }
}

/// <summary>Well-known Web Push tag names emitted by the framework on metric instruments and activity spans.</summary>
[PublicAPI]
public static class WebPushTags
{
    /// <summary>Send outcome: <c>succeeded</c>, <c>unregistered</c>, or <c>failed</c>.</summary>
    public const string Outcome = "headless.webpush.outcome";

    /// <summary>The RFC 8030 <c>Urgency</c> header sent: <c>very-low</c>, <c>low</c>, <c>normal</c>, or <c>high</c>.</summary>
    public const string Urgency = "headless.webpush.urgency";

    /// <summary>The HTTP status code returned by the push service, when an HTTP response was received.</summary>
    public const string StatusCode = "headless.webpush.status_code";
}
