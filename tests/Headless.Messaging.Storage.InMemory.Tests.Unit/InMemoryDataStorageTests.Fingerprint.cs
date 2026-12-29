// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Messaging;

namespace Tests;

public sealed partial class InMemoryDataStorageTests
{
    protected override Task<PersistedFailure?> ReadPersistedFailureAsync(
        bool published,
        Guid storageId,
        CancellationToken cancellationToken
    )
    {
        _EnsureInitialized();
        var rows = published ? _storage!.PublishedMessages : _storage!.ReceivedMessages;

        return Task.FromResult<PersistedFailure?>(
            rows.TryGetValue(storageId, out var row)
                ? new PersistedFailure(
                    published ? null : row.ConsumerIdentity,
                    row.ExceptionInfo,
                    row.FailureFingerprint,
                    row.StatusName.ToString("G")
                )
                : null
        );
    }

    protected override Task<IReadOnlyList<PersistedFailure>> ReadReceivedFailuresAsync(
        string messageId,
        CancellationToken cancellationToken
    )
    {
        _EnsureInitialized();

        return Task.FromResult<IReadOnlyList<PersistedFailure>>(
            _storage!
                .ReceivedMessages.Values.Where(row => string.Equals(row.Origin.Id, messageId, StringComparison.Ordinal))
                .Select(row => new PersistedFailure(
                    row.ConsumerIdentity,
                    row.ExceptionInfo,
                    row.FailureFingerprint,
                    row.StatusName.ToString("G")
                ))
                .ToList()
        );
    }
}
