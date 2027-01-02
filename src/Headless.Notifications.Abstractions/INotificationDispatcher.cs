// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.UnitOfWork;

namespace Headless.Notifications;

/// <summary>
/// Autonomous notification dispatcher that evaluates channel policy, commits send-ledger rows, and enqueues one
/// durable delivery message per allowed <c>(recipient, channel)</c> outside any caller unit of work. It also cancels
/// sends that have not gone out.
/// </summary>
/// <remarks>
/// To commit ledger rows and outbox messages atomically with business writes, dispatch through
/// <c>unit.Notifications.DispatchAsync(...)</c> instead.
/// </remarks>
public interface INotificationDispatcher
{
    /// <summary>
    /// Evaluates channel policy for every recipient in <paramref name="request"/>, records <c>Pending</c> and
    /// <c>Denied</c> rows in the send ledger, and enqueues one delivery message per newly created <c>Pending</c> row.
    /// </summary>
    /// <param name="request">The logical notification request to dispatch.</param>
    /// <param name="cancellationToken">Token used to cancel the operation.</param>
    /// <returns>The per-recipient, per-channel dispatch outcomes.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="request"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">A key, field, or recipient in <paramref name="request"/> is invalid.</exception>
    ValueTask<NotificationDispatchResult> DispatchAsync(
        NotificationRequest request,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Cancels every send of the current tenant that was dispatched with <paramref name="reference"/> and has not gone
    /// out, on every channel and for every recipient.
    /// </summary>
    /// <param name="reference">The application record the sends are about.</param>
    /// <param name="cancellationToken">Token used to cancel the operation.</param>
    /// <returns>How many sends were cancelled, and how many a worker was already sending.</returns>
    /// <remarks>
    /// A waiting send ends as <see cref="NotificationSendStatus.Cancelled"/>. A send a worker holds may already have
    /// reached the provider, so it is never stopped: it keeps the outcome of its attempt, and ends as
    /// <see cref="NotificationSendStatus.Cancelled"/> only when the worker gives it back for a later attempt. An attempt
    /// that ends the send before the provider call, as <see cref="NotificationSendStatus.Denied"/> or
    /// <see cref="NotificationSendStatus.Failed"/>, keeps that status. A send dispatched
    /// after the call is not affected, and dispatching a cancelled event again reports
    /// <see cref="NotificationDispatchOutcome.Duplicate"/>.
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="reference"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">The kind or identifier of <paramref name="reference"/> is
    /// invalid.</exception>
    ValueTask<NotificationCancelResult> CancelAsync(
        NotificationReference reference,
        CancellationToken cancellationToken = default
    );
}

/// <summary>What one cancellation did to the sends of a reference.</summary>
public sealed record NotificationCancelResult
{
    /// <summary>Gets how many waiting sends ended as <see cref="NotificationSendStatus.Cancelled"/>.</summary>
    public required int CancelledCount { get; init; }

    /// <summary>
    /// Gets how many sends a worker was already sending. Each keeps the outcome of its attempt, unless the worker gives
    /// it back for a later attempt; it then ends as <see cref="NotificationSendStatus.Cancelled"/>.
    /// </summary>
    public required int InFlightCount { get; init; }
}

/// <summary>
/// Unit-of-work feature that enlists notification ledger writes and outbox messages in the caller's transaction.
/// Application code calls <c>unit.Notifications</c> rather than resolving this interface directly.
/// </summary>
public interface IUnitOfWorkNotifications : IUnitOfWorkFeature
{
    /// <summary>
    /// Evaluates channel policy, writes send-ledger rows, and enqueues delivery messages through
    /// <c>unit.Outbox</c> inside <paramref name="unitOfWork"/>'s transaction.
    /// </summary>
    /// <param name="unitOfWork">The active unit of work to enlist in.</param>
    /// <param name="request">The logical notification request to dispatch.</param>
    /// <param name="cancellationToken">Token used to cancel the operation.</param>
    /// <returns>The per-recipient, per-channel dispatch outcomes.</returns>
    ValueTask<NotificationDispatchResult> DispatchAsync(
        IUnitOfWork unitOfWork,
        NotificationRequest request,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Cancels the waiting sends of <paramref name="reference"/> inside <paramref name="unitOfWork"/>'s transaction,
    /// with the rules of <see cref="INotificationDispatcher.CancelAsync"/>.
    /// </summary>
    /// <param name="unitOfWork">The active unit of work to enlist in.</param>
    /// <param name="reference">The application record the sends are about.</param>
    /// <param name="cancellationToken">Token used to cancel the operation.</param>
    /// <returns>How many sends were cancelled, and how many a worker was already sending.</returns>
    ValueTask<NotificationCancelResult> CancelAsync(
        IUnitOfWork unitOfWork,
        NotificationReference reference,
        CancellationToken cancellationToken = default
    );
}

/// <summary>
/// Enlisted notification dispatcher bound to one <see cref="IUnitOfWork"/>. Every <see cref="DispatchAsync"/> and
/// <see cref="CancelAsync"/> call writes its ledger rows and outbox messages inside the unit's transaction so they
/// commit or roll back together.
/// </summary>
public sealed class UnitOfWorkNotifications
{
    private readonly IUnitOfWorkNotifications _feature;
    private readonly IUnitOfWork _unitOfWork;

    internal UnitOfWorkNotifications(IUnitOfWorkNotifications feature, IUnitOfWork unitOfWork)
    {
        _feature = Argument.IsNotNull(feature);
        _unitOfWork = Argument.IsNotNull(unitOfWork);
    }

    /// <summary>
    /// Evaluates channel policy, writes <c>Pending</c> and <c>Denied</c> rows to the send ledger, and enqueues one
    /// durable outbox message per allowed channel inside this unit of work's transaction.
    /// </summary>
    /// <param name="request">The logical notification request to dispatch.</param>
    /// <param name="cancellationToken">Token used to cancel the operation.</param>
    /// <returns>The per-recipient, per-channel dispatch outcomes.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="request"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">A key, field, or recipient in <paramref name="request"/> is invalid.</exception>
    /// <exception cref="InvalidOperationException">
    /// The unit of work is not active or cannot host enlisted ledger and outbox writes.
    /// </exception>
    public ValueTask<NotificationDispatchResult> DispatchAsync(
        NotificationRequest request,
        CancellationToken cancellationToken = default
    )
    {
        return _feature.DispatchAsync(_unitOfWork, request, cancellationToken);
    }

    /// <summary>
    /// Cancels every send of the current tenant that was dispatched with <paramref name="reference"/> and has not gone
    /// out, inside this unit of work's transaction. A rollback leaves the sends waiting.
    /// </summary>
    /// <param name="reference">The application record the sends are about.</param>
    /// <param name="cancellationToken">Token used to cancel the operation.</param>
    /// <returns>How many sends were cancelled, and how many a worker was already sending.</returns>
    /// <remarks>
    /// The rules are those of <see cref="INotificationDispatcher.CancelAsync"/>. Every send it counts stays locked until
    /// the unit ends, those a worker is sending included, and the worker waits to record its outcome. Cancel late, and
    /// keep the unit much shorter than the send lease: a worker that waits past its lease cannot record a send the
    /// provider accepted, and the send ends as <see cref="NotificationSendStatus.Unknown"/>.
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="reference"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">The kind or identifier of <paramref name="reference"/> is
    /// invalid.</exception>
    /// <exception cref="InvalidOperationException">
    /// The unit of work is not active or cannot host enlisted ledger writes.
    /// </exception>
    public ValueTask<NotificationCancelResult> CancelAsync(
        NotificationReference reference,
        CancellationToken cancellationToken = default
    )
    {
        return _feature.CancelAsync(_unitOfWork, reference, cancellationToken);
    }
}
