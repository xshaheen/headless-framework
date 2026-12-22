// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Authentication;
using Headless.Checks;

namespace Headless.UnitOfWork;

/// <summary>
/// Adds the enlisted session accessor to <see cref="IUnitOfWork" />, so issuing, revoking, or re-scoping a session commits or rolls back with the
/// business writes of the unit that makes it.
/// </summary>
[PublicAPI]
public static class HeadlessUnitOfWorkSessionsExtensions
{
    private const string _NotRegisteredMessage =
        "Authentication sessions are not registered for this unit of work. Call AddSessions on the "
        + "AddHeadlessAuthentication builder.";

    extension(IUnitOfWork unitOfWork)
    {
        /// <summary>
        /// Gets the authentication sessions bound to this handle: every call through them runs inside this unit's
        /// transaction.
        /// </summary>
        /// <remarks>
        /// Free to read at each call site: the binding is created once per unit, on the first read, and kept as
        /// unit-local state. Reading it on a unit that already completed or rolled back throws.
        /// </remarks>
        /// <exception cref="ArgumentNullException">The unit of work is <see langword="null" />.</exception>
        /// <exception cref="InvalidOperationException">
        /// Authentication sessions are not registered in this host, or the unit is no longer active.
        /// </exception>
        /// <exception cref="ObjectDisposedException">This handle was disposed.</exception>
        public UnitOfWorkSessions Sessions
        {
            get
            {
                Argument.IsNotNull(unitOfWork);

                var feature = unitOfWork.GetFeature<IUnitOfWorkSessions>()
                    ?? throw new InvalidOperationException(_NotRegisteredMessage);

                return unitOfWork.GetOrAdd(feature, static (unit, sessions) => new UnitOfWorkSessions(sessions, unit));
            }
        }
    }
}
