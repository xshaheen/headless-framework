// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Jobs;

/// <summary>
/// Internal per-<c>(ScopeKey, SignalName)</c> bucket row updated when admitting an unmatched early reply, fencing
/// PostgreSQL <c>REPEATABLE READ</c> and SQL Server <c>SNAPSHOT</c> transactions against stale-snapshot quota bypass.
/// </summary>
internal sealed class JobSignalQuotaBucketEntity
{
    public string ScopeKey { get; set; } = null!;
    public string SignalName { get; set; } = null!;
    public long Revision { get; set; }
}
