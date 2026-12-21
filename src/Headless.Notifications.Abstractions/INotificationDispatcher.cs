// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.UnitOfWork;

namespace Headless.Notifications;

/// <summary>
/// Autonomous notification dispatcher that evaluates channel policy, commits send-ledger rows, and enqueues one
/// durable delivery message per allowed <c>(recipient, channel)</c> outside any caller unit of work.
/// </summary>
/// <remarks>
/// To commit ledger rows and outbox messages atomically with business writes, dispatch through
/// <c>unit.Notifications.DispatchAsync(...)</c> instead.
/// </remarks>
[PublicAPI]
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
}

/// <summary>
/// Unit-of-work feature that enlists notification ledger writes and outbox messages in the caller's transaction.
/// Application code calls <c>unit.Notifications</c> rather than resolving this interface directly.
/// </summary>
[PublicAPI]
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
}

/// <summary>
/// Enlisted notification dispatcher bound to one <see cref="IUnitOfWork"/>. Every <see cref="DispatchAsync"/> call
/// writes its ledger rows and outbox messages inside the unit's transaction so both commit or roll back together.
/// </summary>
[PublicAPI]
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
}
