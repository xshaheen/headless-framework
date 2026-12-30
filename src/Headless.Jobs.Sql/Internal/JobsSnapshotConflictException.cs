// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;

namespace Headless.Jobs.Internal;

/// <summary>
/// Thrown when a snapshot-isolated write cannot observe a scope row committed after its snapshot began. Marked
/// transient so retry loops replay the transaction on a fresh snapshot, matching PostgreSQL <c>40001</c> and SQL Server
/// <c>3960</c>.
/// </summary>
internal sealed class JobsSnapshotConflictException(string message, Exception innerException)
    : DbException(message, innerException)
{
    public override bool IsTransient => true;
}
