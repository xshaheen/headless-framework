// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;

namespace Headless.UnitOfWork.Internal;

/// <summary>
/// Implemented by connection-backed unit-of-work resources so <see cref="DbConnectionUnitOfWorkBinding" /> can stamp
/// monotonic connection and transaction binding generations before publishing the unit, and so
/// <see cref="UnitOfWorkBinding{TKey}" /> can evict stale handles whose context lease or binding has expired even
/// when <see cref="IUnitOfWorkResource.IsOwned" /> is <see langword="false" />.
/// </summary>
internal interface IConnectionBindingResource
{
    /// <summary>
    /// True while the underlying context/connection lease and binding generations that created this resource remain
    /// current.
    /// </summary>
    bool IsCurrentLease { get; }

    /// <summary>Gets the connection binding generation stamped on this resource.</summary>
    long ConnectionGeneration { get; }

    /// <summary>Gets the transaction binding generation stamped on this resource.</summary>
    long TransactionGeneration { get; }

    void AttachBinding(long connectionGeneration, long transactionGeneration);
}
