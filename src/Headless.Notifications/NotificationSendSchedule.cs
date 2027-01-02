// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Notifications;

/// <summary>The rules every store and both ends of a delivery share about when a send may go out.</summary>
internal static class NotificationSendSchedule
{
    /// <summary>The denial reason of a send postponed to or past its expiration.</summary>
    public const string PostponedPastExpiryReason = "postponed_past_expiry";

    /// <summary>
    /// How early a delivery may arrive and still be sent. The queue's clock, the host's, and the database's never agree
    /// exactly, and queueing a send again for a gap this short would only make it later.
    /// </summary>
    public static readonly TimeSpan EarlyTolerance = TimeSpan.FromSeconds(5);

    /// <summary>Whether a send due in <paramref name="dueIn"/> has to wait for a later delivery.</summary>
    public static bool IsTooEarly(TimeSpan dueIn) => dueIn > EarlyTolerance;
}
