// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace Headless.PushNotifications.WebPush.Internal;

/// <summary>
/// Metric instruments for the Web Push provider, registered against <see cref="WebPushDiagnostics.Meter"/>.
/// Subscription endpoints and keys are never attached as tags.
/// </summary>
internal static class WebPushMetrics
{
    internal const string SendsName = "headless.webpush.sends";
    internal const string SendDurationName = "headless.webpush.send.duration";

    private static readonly Counter<long> _Sends = WebPushDiagnostics.Meter.CreateCounter<long>(
        SendsName,
        unit: "{send}",
        description: "Web Push sends per subscription, by outcome, urgency, and HTTP status code."
    );

    private static readonly Histogram<double> _SendDuration = WebPushDiagnostics.Meter.CreateHistogram<double>(
        SendDurationName,
        unit: "ms",
        description: "Duration of one Web Push send to one subscription."
    );

    internal static bool AnyEnabled => _Sends.Enabled || _SendDuration.Enabled;

    internal static void RecordSend(PushNotificationResponseStatus status, string urgency, int? statusCode)
    {
        if (!_Sends.Enabled)
        {
            return;
        }

        var tags = new TagList { { WebPushTags.Outcome, OutcomeTag(status) }, { WebPushTags.Urgency, urgency } };

        if (statusCode is { } code)
        {
            tags.Add(WebPushTags.StatusCode, code);
        }

        _Sends.Add(1, tags);
    }

    internal static void RecordSendDuration(TimeSpan duration, string urgency)
    {
        if (!_SendDuration.Enabled)
        {
            return;
        }

        _SendDuration.Record(duration.TotalMilliseconds, new TagList { { WebPushTags.Urgency, urgency } });
    }

    internal static string OutcomeTag(PushNotificationResponseStatus status)
    {
        return status switch
        {
            PushNotificationResponseStatus.Success => "succeeded",
            PushNotificationResponseStatus.Unregistered => "unregistered",
            _ => "failed",
        };
    }
}
