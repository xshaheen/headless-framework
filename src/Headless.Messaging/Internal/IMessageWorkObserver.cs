// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Messaging.Internal;

/// <summary>
/// Hears each stored row this host's publish and consume pipelines take on, so a same-process reader such as the test
/// harness can tell the rows this host works on from rows another host sharing the store left behind.
/// </summary>
/// <remarks>
/// <para>
/// A row is reported when this host stores it (an outbox row, written alone or inside a transaction, or a received row
/// its consumer won admission for), and again each time its dispatcher is handed it: a publish or consume to run, a
/// publish to schedule, or a retry or delayed pickup of a row another host stored. A row can be reported more than
/// once, and a row whose transaction rolls back is reported though it never lands.
/// </para>
/// <para>
/// An observer runs on the delivery path, so it must return at once and never throw.
/// </para>
/// </remarks>
internal interface IMessageWorkObserver
{
    /// <summary>Called when this host stores, or its dispatcher is handed, the row <paramref name="storageId"/>.</summary>
    /// <param name="messageType">The table the row lives in.</param>
    /// <param name="storageId">The row's storage identifier.</param>
    void OnWorkTaken(MessageType messageType, Guid storageId);
}
