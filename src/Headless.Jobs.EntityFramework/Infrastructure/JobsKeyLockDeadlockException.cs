// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;

namespace Headless.Jobs.Infrastructure;

/// <summary>
/// Thrown when SQL Server <c>sys.sp_getapplock</c> selects a transaction-owned Jobs key lock waiter as a deadlock
/// victim (return code <c>-3</c>, which SQL Server reports without raising error <c>1205</c>). Marked transient so
/// relational retry loops replay the transaction on a fresh attempt.
/// </summary>
internal sealed class JobsKeyLockDeadlockException(string message) : DbException(message)
{
    public override bool IsTransient => true;
}
