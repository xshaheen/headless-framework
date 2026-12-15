// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;

namespace Headless.Messaging.Testing;

/// <summary>One outbox insert, after serialization and storage id allocation.</summary>
[PublicAPI]
public sealed class OutboxStoreContext
{
    internal OutboxStoreContext(string name, MediumMessage message, DbTransaction? transaction)
    {
        MessageName = name;
        MessageId = message.Origin.Id;
        StorageId = message.StorageId;
        Lane = message.Lane;
        Content = message.Content;
        Transaction = transaction;
    }

    /// <summary>The resolved topic or queue name.</summary>
    public string MessageName { get; }

    /// <summary>The application message identifier.</summary>
    public string MessageId { get; }

    /// <summary>The identifier allocated for the row.</summary>
    public Guid StorageId { get; }

    /// <summary>The lane on which the row will be dispatched.</summary>
    public MessageLane Lane { get; }

    /// <summary>The serialized envelope. It may contain sensitive data.</summary>
    public string Content { get; }

    /// <summary>The caller's live transaction, if any. Do not complete, dispose or retain it.</summary>
    public DbTransaction? Transaction { get; }
}
