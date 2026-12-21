// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.Notifications;

namespace Headless.UnitOfWork;

/// <summary>
/// Adds the enlisted notification dispatcher accessor to <see cref="IUnitOfWork"/>, so send-ledger rows and outbox
/// fan-out messages commit or roll back atomically with the caller's business writes.
/// </summary>
[PublicAPI]
public static class HeadlessUnitOfWorkNotificationsExtensions
{
    private const string _NotRegisteredMessage =
        "No notifications provider is registered for this unit of work. Configure AddHeadlessNotifications with "
        + "UseInMemory, UsePostgreSql, or UseSqlServer.";

    extension(IUnitOfWork unitOfWork)
    {
        /// <summary>
        /// Gets the notification dispatcher bound to this handle: every call writes send-ledger rows and outbox
        /// messages inside this unit's transaction.
        /// </summary>
        /// <exception cref="ArgumentNullException">The unit of work is <see langword="null"/>.</exception>
        /// <exception cref="InvalidOperationException">
        /// No notifications provider is registered in this host, or the unit is no longer active.
        /// </exception>
        /// <exception cref="ObjectDisposedException">This handle was disposed.</exception>
        public UnitOfWorkNotifications Notifications
        {
            get
            {
                Argument.IsNotNull(unitOfWork);

                var feature = unitOfWork.GetFeature<IUnitOfWorkNotifications>()
                    ?? throw new InvalidOperationException(_NotRegisteredMessage);

                return unitOfWork.GetOrAdd(feature, static (unit, notifications) =>
                    new UnitOfWorkNotifications(notifications, unit)
                );
            }
        }
    }
}
