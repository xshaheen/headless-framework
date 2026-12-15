// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Messaging.Testing;

/// <summary>Controls one undispatched outbox row. The store clock supplies the default timestamps.</summary>
[PublicAPI]
public sealed record OutboxSeedOptions
{
    /// <summary>The message id, generated when omitted.</summary>
    public string? MessageId { get; init; }

    /// <summary>Override the registered contract name.</summary>
    public string? MessageName { get; init; }

    /// <summary>The lane to seed.</summary>
    public MessageLane Lane { get; init; } = MessageLane.Bus;

    /// <summary>Override the insertion time to simulate a backlog.</summary>
    public DateTimeOffset? AddedAt { get; init; }

    /// <summary>When retry pickup can claim the row. Defaults to the insertion time.</summary>
    public DateTimeOffset? NextRetryAt { get; init; }

    /// <summary>Leave the row scheduled with no retry time. Cannot be combined with an explicit retry time.</summary>
    public bool Hold { get; init; }
}
