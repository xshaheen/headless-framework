// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Authentication;
using Headless.Checks;

namespace Headless.UnitOfWork;

/// <summary>
/// Adds the enlisted TOTP accessor to <see cref="IUnitOfWork" />, so enrolling, disabling, or using an authenticator commits or rolls
/// back with the business writes of the unit that makes it.
/// </summary>
[PublicAPI]
public static class HeadlessUnitOfWorkTotpExtensions
{
    private const string _NotRegisteredMessage =
        "TOTP authenticators are not registered for this unit of work. Call AddTotp on the "
        + "AddHeadlessAuthentication builder.";

    extension(IUnitOfWork unitOfWork)
    {
        /// <summary>
        /// Gets the TOTP authenticators bound to this handle: every call through them runs inside this unit's
        /// transaction.
        /// </summary>
        /// <remarks>
        /// Free to read at each call site: the binding is created once per unit, on the first read, and kept as
        /// unit-local state. Reading it on a unit that already completed or rolled back throws.
        /// </remarks>
        /// <exception cref="ArgumentNullException">The unit of work is <see langword="null" />.</exception>
        /// <exception cref="InvalidOperationException">
        /// TOTP authenticators are not registered in this host, or the unit is no longer active.
        /// </exception>
        /// <exception cref="ObjectDisposedException">This handle was disposed.</exception>
        public UnitOfWorkTotp Totp
        {
            get
            {
                Argument.IsNotNull(unitOfWork);

                var feature = unitOfWork.GetFeature<IUnitOfWorkTotp>()
                    ?? throw new InvalidOperationException(_NotRegisteredMessage);

                return unitOfWork.GetOrAdd(feature, static (unit, totp) => new UnitOfWorkTotp(totp, unit));
            }
        }
    }
}
