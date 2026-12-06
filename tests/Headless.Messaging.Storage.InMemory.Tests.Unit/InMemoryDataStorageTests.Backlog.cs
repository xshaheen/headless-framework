// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

public sealed partial class InMemoryDataStorageTests
{
    protected override Task BackdateStoredRowAsync(
        bool published,
        Guid storageId,
        TimeSpan addedAgo,
        TimeSpan? expiresAgo,
        CancellationToken cancellationToken
    )
    {
        _EnsureInitialized();
        var rows = published ? _storage!.PublishedMessages : _storage!.ReceivedMessages;
        var row = rows[storageId];
        var now = _fakeTimeProvider!.GetUtcNow();

        row.Added = now - addedAgo;
        if (expiresAgo is { } ago)
        {
            row.ExpiresAt = now - ago;
        }

        return Task.CompletedTask;
    }
}
