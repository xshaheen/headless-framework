// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Messaging.Persistence;

/// <summary>What storing a delivery that was rejected on arrival did to the received row of its message.</summary>
/// <remarks>
/// The core dead-letters the delivery on <see cref="Stored"/> and <see cref="AlreadyFailed"/>, and commits it on
/// <see cref="Refused"/>. It reports the failure, through metrics, a request's fault reply, and
/// <see cref="RetryPolicyOptions.OnTerminal"/>, only on <see cref="Stored"/>.
/// </remarks>
[PublicAPI]
public enum ReceivedExceptionStoreOutcome
{
    /// <summary>The write applied: the message now has a <see cref="StatusName.Failed"/> row with no retry due.</summary>
    Stored = 0,

    /// <summary>
    /// The row was left as it was, because it is already <see cref="StatusName.Failed"/> with no retry due. An earlier
    /// delivery stored it, and may have stopped before the broker took the message out.
    /// </summary>
    AlreadyFailed = 1,

    /// <summary>
    /// The row was left as it was, because the message is not a failed one: it is <see cref="StatusName.Succeeded"/>, an
    /// attempt holds it under a live lease, or it is <see cref="StatusName.Failed"/> and waits for its next attempt.
    /// </summary>
    Refused = 2,
}
