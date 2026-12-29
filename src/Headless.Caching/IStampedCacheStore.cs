// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Caching;

/// <summary>
/// Store-internal write primitives that return the entry's store-assigned concurrency stamp directly on commit
/// and support atomic stamp-matched removal, avoiding read-back value equality checks under cloning stores.
/// </summary>
internal interface IStampedCacheStore
{
    ValueTask<(bool Committed, string? ConcurrencyStamp)> SetEntryWithStampAsync<T>(
        string key,
        in CacheStoreEntryWrite<T> entry,
        CancellationToken cancellationToken
    );

    ValueTask<(
        bool Committed,
        string? ConcurrencyStamp,
        DateTime? PhysicalExpiresAt,
        DateTime? CreatedAt
    )> UpsertWithStampAsync<T>(string key, T? value, TimeSpan? expiration, CancellationToken cancellationToken);

    ValueTask<bool> RemoveIfStampMatchesAsync(
        string key,
        string expectedConcurrencyStamp,
        CancellationToken cancellationToken
    );
}
