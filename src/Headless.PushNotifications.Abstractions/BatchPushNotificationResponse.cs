// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;

namespace Headless.PushNotifications;

/// <summary>
/// Represents the aggregate result of a multicast send, combining overall counts with per-client outcomes.
/// </summary>
[MustUse("check FailureCount or Responses")]
public sealed class BatchPushNotificationResponse
{
    /// <summary>Gets the number of client identifiers the provider accepted for delivery.</summary>
    public required int SuccessCount { get; init; }

    /// <summary>
    /// Gets the number of client identifiers the provider did not accept. Identifiers reported as
    /// <see cref="PushNotificationResponseStatus.Unregistered"/> are included in this count.
    /// </summary>
    public required int FailureCount { get; init; }

    /// <summary>
    /// Gets one outcome per requested client identifier. Inspect these to act on individual results, for
    /// example to delete identifiers whose <see cref="PushNotificationResponse.Status"/> is
    /// <see cref="PushNotificationResponseStatus.Unregistered"/>.
    /// </summary>
    public required IReadOnlyList<PushNotificationResponse> Responses { get; init; }
}
