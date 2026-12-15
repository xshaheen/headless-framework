// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Messaging;

/// <summary>The message a claimed body belongs to, as <see cref="IMessageClaimCheck.StoreAsync"/> receives it.</summary>
public sealed class MessageClaimStoreContext
{
    /// <summary>Gets the resolved message name.</summary>
    public required string MessageName { get; init; }

    /// <summary>Gets the lane the message is published on.</summary>
    public required MessageLane Lane { get; init; }

    /// <summary>Gets the message identifier.</summary>
    public required string MessageId { get; init; }

    /// <summary>
    /// Gets the instant before which the message is not dispatched, for a delayed or scheduled publish;
    /// <see langword="null"/> for an immediate one.
    /// </summary>
    public DateTimeOffset? NotBefore { get; init; }
}
