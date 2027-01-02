// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace Headless.Notifications.Internal;

/// <summary>
/// The instruments of the <see cref="NotificationsDiagnostics.MeterName"/> meter. Each is recorded after the ledger
/// accepted the change it describes, so a refused or repeated write counts nothing.
/// </summary>
/// <remarks>
/// The meter comes from the host's <see cref="IMeterFactory"/>, so each service provider has its own and two hosts in
/// one process never count into each other.
/// </remarks>
internal sealed class NotificationsMetrics
{
    internal const string SendAttemptsName = "headless.notifications.send.attempts";
    internal const string SendDelayName = "headless.notifications.send.delay";
    internal const string DeliveryUpdatesName = "headless.notifications.delivery.updates";
    internal const string SweepEndedName = "headless.notifications.sweep.ended";

    internal const string TagChannel = "headless.notifications.channel";

    /// <summary><c>sent</c>, <c>retrying</c>, <c>failed</c>, <c>unknown</c>, or <c>denied</c>.</summary>
    internal const string TagOutcome = "headless.notifications.outcome";

    /// <summary>The ledger's failure kind, so a number on a chart can be looked up in the ledger; absent without one.</summary>
    internal const string TagFailureKind = "headless.notifications.failure_kind";

    internal const string TagDeliveryStatus = "headless.notifications.delivery_status";

    /// <summary>Replaces a failure kind that does not have the shape of a name.</summary>
    internal const string OtherFailureKind = "other";

    // From one fast hop to a send that waited out a long queue outage.
    private static readonly double[] _DelayBoundaries =
    [
        0.05,
        0.1,
        0.25,
        0.5,
        1,
        2.5,
        5,
        10,
        30,
        60,
        300,
        900,
        3600,
        21600,
        86400,
    ];

    private readonly Counter<long> _sendAttempts;
    private readonly Histogram<double> _sendDelay;
    private readonly Counter<long> _deliveryUpdates;
    private readonly Counter<long> _sweepEnded;

    public NotificationsMetrics(IMeterFactory meterFactory)
    {
#pragma warning disable CA2000 // The IMeterFactory owns and disposes the meters it creates.
        var meter = meterFactory.Create(NotificationsDiagnostics.MeterName);
#pragma warning restore CA2000

        _sendAttempts = meter.CreateCounter<long>(
            SendAttemptsName,
            unit: "{attempt}",
            description: "Send attempts recorded in the ledger, by channel, outcome, and failure kind."
        );
        _sendDelay = meter.CreateHistogram(
            SendDelayName,
            unit: "s",
            description: "Time from when the send was due until the provider accepted it, by channel. A refused attempt makes the send due again at the time of the refusal.",
            tags: null,
            advice: new InstrumentAdvice<double> { HistogramBucketBoundaries = _DelayBoundaries }
        );
        _deliveryUpdates = meter.CreateCounter<long>(
            DeliveryUpdatesName,
            unit: "{update}",
            description: "Delivery statuses that provider callbacks moved a send to, by channel and status."
        );
        _sweepEnded = meter.CreateCounter<long>(
            SweepEndedName,
            unit: "{send}",
            description: "Sends the abandonment sweep ended because no attempt finished them, by outcome."
        );
    }

    /// <summary>Counts one attempt whose outcome the ledger holds.</summary>
    public void AttemptCompleted(string channel, NotificationChannelSendResult result)
    {
        if (!_sendAttempts.Enabled)
        {
            return;
        }

        var tags = new TagList { { TagChannel, channel }, { TagOutcome, _ToTagValue(result.Outcome) } };

        if (!string.IsNullOrEmpty(result.FailureKind))
        {
            tags.Add(TagFailureKind, _IsName(result.FailureKind) ? result.FailureKind : OtherFailureKind);
        }

        _sendAttempts.Add(1, tags);
    }

    /// <summary>Records how long after its due time a send reached the provider.</summary>
    public void Sent(string channel, TimeSpan sinceDue)
    {
        if (_sendDelay.Enabled)
        {
            // A delivery may arrive a few seconds before the due time, and the database clock can step back.
            _sendDelay.Record(
                Math.Max(0, sinceDue.TotalSeconds),
                new KeyValuePair<string, object?>(TagChannel, channel)
            );
        }
    }

    /// <summary>Counts one callback that moved a send's delivery status.</summary>
    public void DeliveryStatusUpdated(string channel, NotificationDeliveryStatus status)
    {
        if (_deliveryUpdates.Enabled)
        {
            _deliveryUpdates.Add(
                1,
                new TagList { { TagChannel, channel }, { TagDeliveryStatus, _ToTagValue(status) } }
            );
        }
    }

    /// <summary>Counts the sends one sweep ended.</summary>
    public void Swept(NotificationSweepResult result)
    {
        if (!_sweepEnded.Enabled)
        {
            return;
        }

        if (result.ExpiredLeasesMarkedUnknown > 0)
        {
            _sweepEnded.Add(
                result.ExpiredLeasesMarkedUnknown,
                new KeyValuePair<string, object?>(TagOutcome, _ToTagValue(NotificationChannelSendOutcome.Unknown))
            );
        }

        if (result.AbandonedPendingMarkedFailed > 0)
        {
            _sweepEnded.Add(
                result.AbandonedPendingMarkedFailed,
                new KeyValuePair<string, object?>(TagOutcome, _ToTagValue(NotificationChannelSendOutcome.Failed))
            );
        }
    }

    private static string _ToTagValue(NotificationChannelSendOutcome outcome)
    {
        return outcome switch
        {
            NotificationChannelSendOutcome.Sent => "sent",
            NotificationChannelSendOutcome.Retrying => "retrying",
            NotificationChannelSendOutcome.Failed => "failed",
            NotificationChannelSendOutcome.Denied => "denied",
            _ => "unknown",
        };
    }

    private static string _ToTagValue(NotificationDeliveryStatus status)
    {
        return status switch
        {
            NotificationDeliveryStatus.None => "none",
            NotificationDeliveryStatus.Queued => "queued",
            NotificationDeliveryStatus.Sent => "sent",
            NotificationDeliveryStatus.Delivered => "delivered",
            NotificationDeliveryStatus.Opened => "opened",
            NotificationDeliveryStatus.Clicked => "clicked",
            NotificationDeliveryStatus.Failed => "failed",
            NotificationDeliveryStatus.Bounced => "bounced",
            NotificationDeliveryStatus.Complained => "complained",
            _ => "other",
        };
    }

    /// <summary>
    /// Whether a failure kind reads as a name. An application's own sender can put any text there, and an address or a
    /// phone number must not reach a metrics backend.
    /// </summary>
    private static bool _IsName(string failureKind)
    {
        if (failureKind.Length > NotificationFieldLimits.FailureKindMaxLength || !char.IsAsciiLetter(failureKind[0]))
        {
            return false;
        }

        foreach (var character in failureKind)
        {
            if (!char.IsAsciiLetterOrDigit(character) && character is not ('_' or '.' or '-'))
            {
                return false;
            }
        }

        return true;
    }
}
