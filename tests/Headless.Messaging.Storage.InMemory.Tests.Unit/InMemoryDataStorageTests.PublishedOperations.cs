// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Fencing;

namespace Tests;

public sealed partial class InMemoryDataStorageTests
{
    protected override Task SetPublishedLeaseAsync(
        Guid storageId,
        TimeSpan liveFor,
        CancellationToken cancellationToken
    )
    {
        _EnsureInitialized();
        var row = _storage!.PublishedMessages[storageId];
        row.Lease = new RowLeaseSnapshot(
            row.Lease.Generation + 1,
            RowLeaseState.Active,
            TimeProvider.GetUtcNow() + liveFor,
            "another-node",
            row.Lease.TakeoverCount
        );

        return Task.CompletedTask;
    }
}
