// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Messaging.Internal;

/// <summary>
/// Hears every state write the publish and consume pipelines made to a stored row, after the write or transaction
/// committed, so a same-process reader such as the dashboard or test harness can observe the change without waiting
/// for its next poll of the store.
/// </summary>
/// <remarks>
/// <para>
/// Only writes that landed and are durably committed are reported: a sender's or a consumer's state change of a row
/// it holds, including a transactional inbox commit after the attempt's database transaction commits. An outbox row
/// written inside an application transaction is not reported at insert time, because it may not have committed yet; a
/// change read of the store finds it instead.
/// </para>
/// <para>
/// An observer runs on the delivery path, so it must return at once and never throw: queue the work and do it
/// elsewhere.
/// </para>
/// </remarks>
internal interface IMessageStateObserver
{
    /// <summary>Called after <paramref name="message"/>'s state write landed and committed in its store.</summary>
    /// <param name="messageType">The table the row lives in.</param>
    /// <param name="message">The row as the pipeline holds it after the write.</param>
    /// <param name="status">
    /// The status written by this transition, or <see langword="null"/> when the write only adjusted scheduling or
    /// lease metadata without changing <c>StatusName</c> (such as a rate-limit deferral).
    /// </param>
    /// <param name="isTerminal">
    /// <see langword="true"/> when the write settled the row into a terminal state (<see cref="StatusName.Succeeded"/>
    /// or <see cref="StatusName.Failed"/> with no scheduled retry).
    /// </param>
    void OnStateWritten(
        MessageType messageType,
        MediumMessage message,
        StatusName? status = null,
        bool isTerminal = false
    );
}
