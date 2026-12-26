// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;

namespace Headless.Caching;

/// <summary>
/// The calls of <see cref="ICache" /> and <see cref="ICache{T}" /> that take a declared <see cref="CacheEntry{TKey, TValue}" />
/// or <see cref="CacheEntry{TValue}" /> instead of a string. Each one forms the string and calls the string member, so
/// every provider and every scope behaves the same for both.
/// </summary>
[PublicAPI]
public static class CacheEntryExtensions
{
    extension(ICache cache)
    {
        /// <inheritdoc cref="ICache.GetOrAddAsync{T}(string, Func{CancellationToken, ValueTask{T}}, CacheEntryOptions, CancellationToken)" />
        public ValueTask<CacheValue<TValue>> GetOrAddAsync<TKey, TValue>(
            CacheEntry<TKey, TValue> entry,
            TKey key,
            Func<CancellationToken, ValueTask<TValue?>> factory,
            CacheEntryOptions options,
            CancellationToken cancellationToken = default
        )
            where TKey : notnull =>
            Argument
                .IsNotNull(cache)
                .GetOrAddAsync(Argument.IsNotNull(entry).GetKey(key), factory, options, cancellationToken);

        /// <inheritdoc cref="ICache.GetOrAddAsync{T}(string, Func{CacheFactoryContext{T}, CancellationToken, ValueTask{CacheFactoryResult{T}}}, CacheEntryOptions, CancellationToken)" />
        public ValueTask<CacheValue<TValue>> GetOrAddAsync<TKey, TValue>(
            CacheEntry<TKey, TValue> entry,
            TKey key,
            Func<CacheFactoryContext<TValue>, CancellationToken, ValueTask<CacheFactoryResult<TValue>>> factory,
            CacheEntryOptions options,
            CancellationToken cancellationToken = default
        )
            where TKey : notnull =>
            Argument
                .IsNotNull(cache)
                .GetOrAddAsync(Argument.IsNotNull(entry).GetKey(key), factory, options, cancellationToken);

        /// <inheritdoc cref="CacheDefaultEntryExtensions.GetOrAddAsync{T}(ICache, string, Func{CancellationToken, ValueTask{T}}, CancellationToken)" />
        public ValueTask<CacheValue<TValue>> GetOrAddAsync<TKey, TValue>(
            CacheEntry<TKey, TValue> entry,
            TKey key,
            Func<CancellationToken, ValueTask<TValue?>> factory,
            CancellationToken cancellationToken = default
        )
            where TKey : notnull =>
            Argument.IsNotNull(cache).GetOrAddAsync(Argument.IsNotNull(entry).GetKey(key), factory, cancellationToken);

        /// <inheritdoc cref="CacheDefaultEntryExtensions.GetOrAddAsync{T}(ICache, string, Func{CacheFactoryContext{T}, CancellationToken, ValueTask{CacheFactoryResult{T}}}, CancellationToken)" />
        public ValueTask<CacheValue<TValue>> GetOrAddAsync<TKey, TValue>(
            CacheEntry<TKey, TValue> entry,
            TKey key,
            Func<CacheFactoryContext<TValue>, CancellationToken, ValueTask<CacheFactoryResult<TValue>>> factory,
            CancellationToken cancellationToken = default
        )
            where TKey : notnull =>
            Argument.IsNotNull(cache).GetOrAddAsync(Argument.IsNotNull(entry).GetKey(key), factory, cancellationToken);

        /// <inheritdoc cref="ICache.GetAsync{T}(string, CancellationToken)" />
        public ValueTask<CacheValue<TValue>> GetAsync<TKey, TValue>(
            CacheEntry<TKey, TValue> entry,
            TKey key,
            CancellationToken cancellationToken = default
        )
            where TKey : notnull =>
            Argument.IsNotNull(cache).GetAsync<TValue>(Argument.IsNotNull(entry).GetKey(key), cancellationToken);

        /// <inheritdoc cref="ICache.ExistsAsync(string, CancellationToken)" />
        public ValueTask<bool> ExistsAsync<TKey, TValue>(
            CacheEntry<TKey, TValue> entry,
            TKey key,
            CancellationToken cancellationToken = default
        )
            where TKey : notnull =>
            Argument.IsNotNull(cache).ExistsAsync(Argument.IsNotNull(entry).GetKey(key), cancellationToken);

        /// <inheritdoc cref="ICache.GetExpirationAsync(string, CancellationToken)" />
        public ValueTask<TimeSpan?> GetExpirationAsync<TKey, TValue>(
            CacheEntry<TKey, TValue> entry,
            TKey key,
            CancellationToken cancellationToken = default
        )
            where TKey : notnull =>
            Argument.IsNotNull(cache).GetExpirationAsync(Argument.IsNotNull(entry).GetKey(key), cancellationToken);

        /// <inheritdoc cref="ICache.UpsertAsync{T}(string, T, TimeSpan?, CancellationToken)" />
        public ValueTask<bool> UpsertAsync<TKey, TValue>(
            CacheEntry<TKey, TValue> entry,
            TKey key,
            TValue? value,
            TimeSpan? expiration,
            CancellationToken cancellationToken = default
        )
            where TKey : notnull =>
            Argument
                .IsNotNull(cache)
                .UpsertAsync(Argument.IsNotNull(entry).GetKey(key), value, expiration, cancellationToken);

        /// <inheritdoc cref="ICache.UpsertEntryAsync{T}(string, T, CacheEntryOptions, CancellationToken)" />
        public ValueTask<bool> UpsertEntryAsync<TKey, TValue>(
            CacheEntry<TKey, TValue> entry,
            TKey key,
            TValue? value,
            CacheEntryOptions options,
            CancellationToken cancellationToken = default
        )
            where TKey : notnull =>
            Argument
                .IsNotNull(cache)
                .UpsertEntryAsync(Argument.IsNotNull(entry).GetKey(key), value, options, cancellationToken);

        /// <inheritdoc cref="ICache.TryInsertAsync{T}(string, T, TimeSpan?, CancellationToken)" />
        public ValueTask<bool> TryInsertAsync<TKey, TValue>(
            CacheEntry<TKey, TValue> entry,
            TKey key,
            TValue? value,
            TimeSpan? expiration,
            CancellationToken cancellationToken = default
        )
            where TKey : notnull =>
            Argument
                .IsNotNull(cache)
                .TryInsertAsync(Argument.IsNotNull(entry).GetKey(key), value, expiration, cancellationToken);

        /// <inheritdoc cref="ICache.TryReplaceAsync{T}(string, T, TimeSpan?, CancellationToken)" />
        public ValueTask<bool> TryReplaceAsync<TKey, TValue>(
            CacheEntry<TKey, TValue> entry,
            TKey key,
            TValue? value,
            TimeSpan? expiration,
            CancellationToken cancellationToken = default
        )
            where TKey : notnull =>
            Argument
                .IsNotNull(cache)
                .TryReplaceAsync(Argument.IsNotNull(entry).GetKey(key), value, expiration, cancellationToken);

        /// <inheritdoc cref="ICache.TryReplaceIfEqualAsync{T}(string, T, T, TimeSpan?, CancellationToken)" />
        public ValueTask<bool> TryReplaceIfEqualAsync<TKey, TValue>(
            CacheEntry<TKey, TValue> entry,
            TKey key,
            TValue? expected,
            TValue? value,
            TimeSpan? expiration,
            CancellationToken cancellationToken = default
        )
            where TKey : notnull =>
            Argument
                .IsNotNull(cache)
                .TryReplaceIfEqualAsync(
                    Argument.IsNotNull(entry).GetKey(key),
                    expected,
                    value,
                    expiration,
                    cancellationToken
                );

        /// <inheritdoc cref="ICache.RefreshAsync(string, CancellationToken)" />
        public ValueTask RefreshAsync<TKey, TValue>(
            CacheEntry<TKey, TValue> entry,
            TKey key,
            CancellationToken cancellationToken = default
        )
            where TKey : notnull =>
            Argument.IsNotNull(cache).RefreshAsync(Argument.IsNotNull(entry).GetKey(key), cancellationToken);

        /// <inheritdoc cref="ICache.ExpireAsync(string, CancellationToken)" />
        public ValueTask<bool> ExpireAsync<TKey, TValue>(
            CacheEntry<TKey, TValue> entry,
            TKey key,
            CancellationToken cancellationToken = default
        )
            where TKey : notnull =>
            Argument.IsNotNull(cache).ExpireAsync(Argument.IsNotNull(entry).GetKey(key), cancellationToken);

        /// <inheritdoc cref="ICache.RemoveAsync(string, CancellationToken)" />
        public ValueTask<bool> RemoveAsync<TKey, TValue>(
            CacheEntry<TKey, TValue> entry,
            TKey key,
            CancellationToken cancellationToken = default
        )
            where TKey : notnull =>
            Argument.IsNotNull(cache).RemoveAsync(Argument.IsNotNull(entry).GetKey(key), cancellationToken);

        /// <inheritdoc cref="ICache.RemoveIfEqualAsync{T}(string, T, CancellationToken)" />
        public ValueTask<bool> RemoveIfEqualAsync<TKey, TValue>(
            CacheEntry<TKey, TValue> entry,
            TKey key,
            TValue? expected,
            CancellationToken cancellationToken = default
        )
            where TKey : notnull =>
            Argument
                .IsNotNull(cache)
                .RemoveIfEqualAsync(Argument.IsNotNull(entry).GetKey(key), expected, cancellationToken);

        /// <inheritdoc cref="ICache.SetAddAsync{T}(string, IEnumerable{T}, TimeSpan?, CancellationToken)" />
        public ValueTask<long> SetAddAsync<TKey, TValue>(
            CacheEntry<TKey, TValue> entry,
            TKey key,
            IEnumerable<TValue> value,
            TimeSpan? expiration,
            CancellationToken cancellationToken = default
        )
            where TKey : notnull =>
            Argument
                .IsNotNull(cache)
                .SetAddAsync(Argument.IsNotNull(entry).GetKey(key), value, expiration, cancellationToken);

        /// <inheritdoc cref="ICache.SetRemoveAsync{T}(string, IEnumerable{T}, TimeSpan?, CancellationToken)" />
        public ValueTask<long> SetRemoveAsync<TKey, TValue>(
            CacheEntry<TKey, TValue> entry,
            TKey key,
            IEnumerable<TValue> value,
            TimeSpan? expiration,
            CancellationToken cancellationToken = default
        )
            where TKey : notnull =>
            Argument
                .IsNotNull(cache)
                .SetRemoveAsync(Argument.IsNotNull(entry).GetKey(key), value, expiration, cancellationToken);

        /// <inheritdoc cref="ICache.GetSetAsync{T}(string, int, int, CancellationToken)" />
        public ValueTask<CacheValue<ICollection<TValue>>> GetSetAsync<TKey, TValue>(
            CacheEntry<TKey, TValue> entry,
            TKey key,
            int pageIndex = 1,
            int pageSize = 100,
            CancellationToken cancellationToken = default
        )
            where TKey : notnull =>
            Argument
                .IsNotNull(cache)
                .GetSetAsync<TValue>(Argument.IsNotNull(entry).GetKey(key), pageIndex, pageSize, cancellationToken);

        /// <inheritdoc cref="ICache.GetAllSetMembersAsync{T}(string, CancellationToken)" />
        public ValueTask<CacheValue<ICollection<TValue>>> GetAllSetMembersAsync<TKey, TValue>(
            CacheEntry<TKey, TValue> entry,
            TKey key,
            CancellationToken cancellationToken = default
        )
            where TKey : notnull =>
            Argument
                .IsNotNull(cache)
                .GetAllSetMembersAsync<TValue>(Argument.IsNotNull(entry).GetKey(key), cancellationToken);

        /// <inheritdoc cref="ICache.GetOrAddAsync{T}(string, Func{CancellationToken, ValueTask{T}}, CacheEntryOptions, CancellationToken)" />
        public ValueTask<CacheValue<TValue>> GetOrAddAsync<TValue>(
            CacheEntry<TValue> entry,
            Func<CancellationToken, ValueTask<TValue?>> factory,
            CacheEntryOptions options,
            CancellationToken cancellationToken = default
        ) =>
            Argument
                .IsNotNull(cache)
                .GetOrAddAsync(Argument.IsNotNull(entry).Name, factory, options, cancellationToken);

        /// <inheritdoc cref="ICache.GetOrAddAsync{T}(string, Func{CacheFactoryContext{T}, CancellationToken, ValueTask{CacheFactoryResult{T}}}, CacheEntryOptions, CancellationToken)" />
        public ValueTask<CacheValue<TValue>> GetOrAddAsync<TValue>(
            CacheEntry<TValue> entry,
            Func<CacheFactoryContext<TValue>, CancellationToken, ValueTask<CacheFactoryResult<TValue>>> factory,
            CacheEntryOptions options,
            CancellationToken cancellationToken = default
        ) =>
            Argument
                .IsNotNull(cache)
                .GetOrAddAsync(Argument.IsNotNull(entry).Name, factory, options, cancellationToken);

        /// <inheritdoc cref="CacheDefaultEntryExtensions.GetOrAddAsync{T}(ICache, string, Func{CancellationToken, ValueTask{T}}, CancellationToken)" />
        public ValueTask<CacheValue<TValue>> GetOrAddAsync<TValue>(
            CacheEntry<TValue> entry,
            Func<CancellationToken, ValueTask<TValue?>> factory,
            CancellationToken cancellationToken = default
        ) => Argument.IsNotNull(cache).GetOrAddAsync(Argument.IsNotNull(entry).Name, factory, cancellationToken);

        /// <inheritdoc cref="CacheDefaultEntryExtensions.GetOrAddAsync{T}(ICache, string, Func{CacheFactoryContext{T}, CancellationToken, ValueTask{CacheFactoryResult{T}}}, CancellationToken)" />
        public ValueTask<CacheValue<TValue>> GetOrAddAsync<TValue>(
            CacheEntry<TValue> entry,
            Func<CacheFactoryContext<TValue>, CancellationToken, ValueTask<CacheFactoryResult<TValue>>> factory,
            CancellationToken cancellationToken = default
        ) => Argument.IsNotNull(cache).GetOrAddAsync(Argument.IsNotNull(entry).Name, factory, cancellationToken);

        /// <inheritdoc cref="ICache.GetAsync{T}(string, CancellationToken)" />
        public ValueTask<CacheValue<TValue>> GetAsync<TValue>(
            CacheEntry<TValue> entry,
            CancellationToken cancellationToken = default
        ) => Argument.IsNotNull(cache).GetAsync<TValue>(Argument.IsNotNull(entry).Name, cancellationToken);

        /// <inheritdoc cref="ICache.ExistsAsync(string, CancellationToken)" />
        public ValueTask<bool> ExistsAsync<TValue>(
            CacheEntry<TValue> entry,
            CancellationToken cancellationToken = default
        ) => Argument.IsNotNull(cache).ExistsAsync(Argument.IsNotNull(entry).Name, cancellationToken);

        /// <inheritdoc cref="ICache.GetExpirationAsync(string, CancellationToken)" />
        public ValueTask<TimeSpan?> GetExpirationAsync<TValue>(
            CacheEntry<TValue> entry,
            CancellationToken cancellationToken = default
        ) => Argument.IsNotNull(cache).GetExpirationAsync(Argument.IsNotNull(entry).Name, cancellationToken);

        /// <inheritdoc cref="ICache.UpsertAsync{T}(string, T, TimeSpan?, CancellationToken)" />
        public ValueTask<bool> UpsertAsync<TValue>(
            CacheEntry<TValue> entry,
            TValue? value,
            TimeSpan? expiration,
            CancellationToken cancellationToken = default
        ) =>
            Argument.IsNotNull(cache).UpsertAsync(Argument.IsNotNull(entry).Name, value, expiration, cancellationToken);

        /// <inheritdoc cref="ICache.UpsertEntryAsync{T}(string, T, CacheEntryOptions, CancellationToken)" />
        public ValueTask<bool> UpsertEntryAsync<TValue>(
            CacheEntry<TValue> entry,
            TValue? value,
            CacheEntryOptions options,
            CancellationToken cancellationToken = default
        ) =>
            Argument
                .IsNotNull(cache)
                .UpsertEntryAsync(Argument.IsNotNull(entry).Name, value, options, cancellationToken);

        /// <inheritdoc cref="ICache.TryInsertAsync{T}(string, T, TimeSpan?, CancellationToken)" />
        public ValueTask<bool> TryInsertAsync<TValue>(
            CacheEntry<TValue> entry,
            TValue? value,
            TimeSpan? expiration,
            CancellationToken cancellationToken = default
        ) =>
            Argument
                .IsNotNull(cache)
                .TryInsertAsync(Argument.IsNotNull(entry).Name, value, expiration, cancellationToken);

        /// <inheritdoc cref="ICache.TryReplaceAsync{T}(string, T, TimeSpan?, CancellationToken)" />
        public ValueTask<bool> TryReplaceAsync<TValue>(
            CacheEntry<TValue> entry,
            TValue? value,
            TimeSpan? expiration,
            CancellationToken cancellationToken = default
        ) =>
            Argument
                .IsNotNull(cache)
                .TryReplaceAsync(Argument.IsNotNull(entry).Name, value, expiration, cancellationToken);

        /// <inheritdoc cref="ICache.TryReplaceIfEqualAsync{T}(string, T, T, TimeSpan?, CancellationToken)" />
        public ValueTask<bool> TryReplaceIfEqualAsync<TValue>(
            CacheEntry<TValue> entry,
            TValue? expected,
            TValue? value,
            TimeSpan? expiration,
            CancellationToken cancellationToken = default
        ) =>
            Argument
                .IsNotNull(cache)
                .TryReplaceIfEqualAsync(Argument.IsNotNull(entry).Name, expected, value, expiration, cancellationToken);

        /// <inheritdoc cref="ICache.RefreshAsync(string, CancellationToken)" />
        public ValueTask RefreshAsync<TValue>(
            CacheEntry<TValue> entry,
            CancellationToken cancellationToken = default
        ) => Argument.IsNotNull(cache).RefreshAsync(Argument.IsNotNull(entry).Name, cancellationToken);

        /// <inheritdoc cref="ICache.ExpireAsync(string, CancellationToken)" />
        public ValueTask<bool> ExpireAsync<TValue>(
            CacheEntry<TValue> entry,
            CancellationToken cancellationToken = default
        ) => Argument.IsNotNull(cache).ExpireAsync(Argument.IsNotNull(entry).Name, cancellationToken);

        /// <inheritdoc cref="ICache.RemoveAsync(string, CancellationToken)" />
        public ValueTask<bool> RemoveAsync<TValue>(
            CacheEntry<TValue> entry,
            CancellationToken cancellationToken = default
        ) => Argument.IsNotNull(cache).RemoveAsync(Argument.IsNotNull(entry).Name, cancellationToken);

        /// <inheritdoc cref="ICache.RemoveIfEqualAsync{T}(string, T, CancellationToken)" />
        public ValueTask<bool> RemoveIfEqualAsync<TValue>(
            CacheEntry<TValue> entry,
            TValue? expected,
            CancellationToken cancellationToken = default
        ) => Argument.IsNotNull(cache).RemoveIfEqualAsync(Argument.IsNotNull(entry).Name, expected, cancellationToken);

        /// <inheritdoc cref="ICache.SetAddAsync{T}(string, IEnumerable{T}, TimeSpan?, CancellationToken)" />
        public ValueTask<long> SetAddAsync<TValue>(
            CacheEntry<TValue> entry,
            IEnumerable<TValue> value,
            TimeSpan? expiration,
            CancellationToken cancellationToken = default
        ) =>
            Argument.IsNotNull(cache).SetAddAsync(Argument.IsNotNull(entry).Name, value, expiration, cancellationToken);

        /// <inheritdoc cref="ICache.SetRemoveAsync{T}(string, IEnumerable{T}, TimeSpan?, CancellationToken)" />
        public ValueTask<long> SetRemoveAsync<TValue>(
            CacheEntry<TValue> entry,
            IEnumerable<TValue> value,
            TimeSpan? expiration,
            CancellationToken cancellationToken = default
        ) =>
            Argument
                .IsNotNull(cache)
                .SetRemoveAsync(Argument.IsNotNull(entry).Name, value, expiration, cancellationToken);

        /// <inheritdoc cref="ICache.GetSetAsync{T}(string, int, int, CancellationToken)" />
        public ValueTask<CacheValue<ICollection<TValue>>> GetSetAsync<TValue>(
            CacheEntry<TValue> entry,
            int pageIndex = 1,
            int pageSize = 100,
            CancellationToken cancellationToken = default
        ) =>
            Argument
                .IsNotNull(cache)
                .GetSetAsync<TValue>(Argument.IsNotNull(entry).Name, pageIndex, pageSize, cancellationToken);

        /// <inheritdoc cref="ICache.GetAllSetMembersAsync{T}(string, CancellationToken)" />
        public ValueTask<CacheValue<ICollection<TValue>>> GetAllSetMembersAsync<TValue>(
            CacheEntry<TValue> entry,
            CancellationToken cancellationToken = default
        ) => Argument.IsNotNull(cache).GetAllSetMembersAsync<TValue>(Argument.IsNotNull(entry).Name, cancellationToken);

        /// <inheritdoc cref="ICache.IncrementAsync(string, long, TimeSpan?, CancellationToken)" />
        public ValueTask<long> IncrementAsync<TKey>(
            CacheEntry<TKey, long> entry,
            TKey key,
            long amount,
            TimeSpan? expiration,
            CancellationToken cancellationToken = default
        )
            where TKey : notnull =>
            Argument
                .IsNotNull(cache)
                .IncrementAsync(Argument.IsNotNull(entry).GetKey(key), amount, expiration, cancellationToken);

        /// <inheritdoc cref="ICache.IncrementAsync(string, double, TimeSpan?, CancellationToken)" />
        public ValueTask<double> IncrementAsync<TKey>(
            CacheEntry<TKey, double> entry,
            TKey key,
            double amount,
            TimeSpan? expiration,
            CancellationToken cancellationToken = default
        )
            where TKey : notnull =>
            Argument
                .IsNotNull(cache)
                .IncrementAsync(Argument.IsNotNull(entry).GetKey(key), amount, expiration, cancellationToken);

        /// <inheritdoc cref="ICache.SetIfHigherAsync(string, long, TimeSpan?, CancellationToken)" />
        public ValueTask<long> SetIfHigherAsync<TKey>(
            CacheEntry<TKey, long> entry,
            TKey key,
            long value,
            TimeSpan? expiration,
            CancellationToken cancellationToken = default
        )
            where TKey : notnull =>
            Argument
                .IsNotNull(cache)
                .SetIfHigherAsync(Argument.IsNotNull(entry).GetKey(key), value, expiration, cancellationToken);

        /// <inheritdoc cref="ICache.SetIfHigherAsync(string, double, TimeSpan?, CancellationToken)" />
        public ValueTask<double> SetIfHigherAsync<TKey>(
            CacheEntry<TKey, double> entry,
            TKey key,
            double value,
            TimeSpan? expiration,
            CancellationToken cancellationToken = default
        )
            where TKey : notnull =>
            Argument
                .IsNotNull(cache)
                .SetIfHigherAsync(Argument.IsNotNull(entry).GetKey(key), value, expiration, cancellationToken);

        /// <inheritdoc cref="ICache.SetIfLowerAsync(string, long, TimeSpan?, CancellationToken)" />
        public ValueTask<long> SetIfLowerAsync<TKey>(
            CacheEntry<TKey, long> entry,
            TKey key,
            long value,
            TimeSpan? expiration,
            CancellationToken cancellationToken = default
        )
            where TKey : notnull =>
            Argument
                .IsNotNull(cache)
                .SetIfLowerAsync(Argument.IsNotNull(entry).GetKey(key), value, expiration, cancellationToken);

        /// <inheritdoc cref="ICache.SetIfLowerAsync(string, double, TimeSpan?, CancellationToken)" />
        public ValueTask<double> SetIfLowerAsync<TKey>(
            CacheEntry<TKey, double> entry,
            TKey key,
            double value,
            TimeSpan? expiration,
            CancellationToken cancellationToken = default
        )
            where TKey : notnull =>
            Argument
                .IsNotNull(cache)
                .SetIfLowerAsync(Argument.IsNotNull(entry).GetKey(key), value, expiration, cancellationToken);

        /// <inheritdoc cref="ICache.IncrementAsync(string, long, TimeSpan?, CancellationToken)" />
        public ValueTask<long> IncrementAsync(
            CacheEntry<long> entry,
            long amount,
            TimeSpan? expiration,
            CancellationToken cancellationToken = default
        ) =>
            Argument
                .IsNotNull(cache)
                .IncrementAsync(Argument.IsNotNull(entry).Name, amount, expiration, cancellationToken);

        /// <inheritdoc cref="ICache.IncrementAsync(string, double, TimeSpan?, CancellationToken)" />
        public ValueTask<double> IncrementAsync(
            CacheEntry<double> entry,
            double amount,
            TimeSpan? expiration,
            CancellationToken cancellationToken = default
        ) =>
            Argument
                .IsNotNull(cache)
                .IncrementAsync(Argument.IsNotNull(entry).Name, amount, expiration, cancellationToken);

        /// <inheritdoc cref="ICache.SetIfHigherAsync(string, long, TimeSpan?, CancellationToken)" />
        public ValueTask<long> SetIfHigherAsync(
            CacheEntry<long> entry,
            long value,
            TimeSpan? expiration,
            CancellationToken cancellationToken = default
        ) =>
            Argument
                .IsNotNull(cache)
                .SetIfHigherAsync(Argument.IsNotNull(entry).Name, value, expiration, cancellationToken);

        /// <inheritdoc cref="ICache.SetIfHigherAsync(string, double, TimeSpan?, CancellationToken)" />
        public ValueTask<double> SetIfHigherAsync(
            CacheEntry<double> entry,
            double value,
            TimeSpan? expiration,
            CancellationToken cancellationToken = default
        ) =>
            Argument
                .IsNotNull(cache)
                .SetIfHigherAsync(Argument.IsNotNull(entry).Name, value, expiration, cancellationToken);

        /// <inheritdoc cref="ICache.SetIfLowerAsync(string, long, TimeSpan?, CancellationToken)" />
        public ValueTask<long> SetIfLowerAsync(
            CacheEntry<long> entry,
            long value,
            TimeSpan? expiration,
            CancellationToken cancellationToken = default
        ) =>
            Argument
                .IsNotNull(cache)
                .SetIfLowerAsync(Argument.IsNotNull(entry).Name, value, expiration, cancellationToken);

        /// <inheritdoc cref="ICache.SetIfLowerAsync(string, double, TimeSpan?, CancellationToken)" />
        public ValueTask<double> SetIfLowerAsync(
            CacheEntry<double> entry,
            double value,
            TimeSpan? expiration,
            CancellationToken cancellationToken = default
        ) =>
            Argument
                .IsNotNull(cache)
                .SetIfLowerAsync(Argument.IsNotNull(entry).Name, value, expiration, cancellationToken);

        /// <summary>Reads several values of one entry in one call.</summary>
        /// <returns>The value found or missed for each key, under the key the caller passed.</returns>
        public async ValueTask<IDictionary<TKey, CacheValue<TValue>>> GetAllAsync<TKey, TValue>(
            CacheEntry<TKey, TValue> entry,
            IEnumerable<TKey> keys,
            CancellationToken cancellationToken = default
        )
            where TKey : notnull
        {
            Argument.IsNotNull(cache);

            var stored = _GetStoredKeys(entry, keys);
            var values = await cache.GetAllAsync<TValue>(stored.Keys, cancellationToken).ConfigureAwait(false);
            var result = new Dictionary<TKey, CacheValue<TValue>>(values.Count);

            foreach (var (storedKey, value) in values)
            {
                result[stored[storedKey]] = value;
            }

            return result;
        }

        /// <inheritdoc cref="ICache.UpsertAllAsync{T}(IDictionary{string, T}, TimeSpan?, CancellationToken)" />
        public ValueTask<int> UpsertAllAsync<TKey, TValue>(
            CacheEntry<TKey, TValue> entry,
            IReadOnlyDictionary<TKey, TValue> values,
            TimeSpan? expiration,
            CancellationToken cancellationToken = default
        )
            where TKey : notnull =>
            Argument.IsNotNull(cache).UpsertAllAsync(_GetStoredValues(entry, values), expiration, cancellationToken);

        /// <inheritdoc cref="ICache.TryInsertAllAsync{T}(IDictionary{string, T}, TimeSpan?, CancellationToken)" />
        public ValueTask<int> TryInsertAllAsync<TKey, TValue>(
            CacheEntry<TKey, TValue> entry,
            IReadOnlyDictionary<TKey, TValue> values,
            TimeSpan? expiration,
            CancellationToken cancellationToken = default
        )
            where TKey : notnull =>
            Argument.IsNotNull(cache).TryInsertAllAsync(_GetStoredValues(entry, values), expiration, cancellationToken);

        /// <inheritdoc cref="ICache.RemoveAllAsync(IEnumerable{string}, CancellationToken)" />
        public ValueTask<int> RemoveAllAsync<TKey, TValue>(
            CacheEntry<TKey, TValue> entry,
            IEnumerable<TKey> keys,
            CancellationToken cancellationToken = default
        )
            where TKey : notnull =>
            Argument.IsNotNull(cache).RemoveAllAsync(_GetStoredKeys(entry, keys).Keys, cancellationToken);
    }

    extension(IRemoteCache cache)
    {
        /// <inheritdoc cref="IRemoteCache.GetWithExpirationAsync{T}(string, CancellationToken)" />
        public ValueTask<CacheValueWithExpiration<TValue>> GetWithExpirationAsync<TKey, TValue>(
            CacheEntry<TKey, TValue> entry,
            TKey key,
            CancellationToken cancellationToken = default
        )
            where TKey : notnull =>
            Argument
                .IsNotNull(cache)
                .GetWithExpirationAsync<TValue>(Argument.IsNotNull(entry).GetKey(key), cancellationToken);

        /// <inheritdoc cref="IRemoteCache.GetAllWithExpirationAsync{T}(IEnumerable{string}, CancellationToken)" />
        /// <returns>The entries that were found, by the keys that were passed.</returns>
        public async ValueTask<IDictionary<TKey, CacheValueWithExpiration<TValue>>> GetAllWithExpirationAsync<
            TKey,
            TValue
        >(CacheEntry<TKey, TValue> entry, IEnumerable<TKey> keys, CancellationToken cancellationToken = default)
            where TKey : notnull
        {
            Argument.IsNotNull(cache);

            var stored = _GetStoredKeys(entry, keys);
            var values = await cache
                .GetAllWithExpirationAsync<TValue>(stored.Keys, cancellationToken)
                .ConfigureAwait(false);
            var result = new Dictionary<TKey, CacheValueWithExpiration<TValue>>(values.Count);

            foreach (var (storedKey, value) in values)
            {
                result[stored[storedKey]] = value;
            }

            return result;
        }

        /// <inheritdoc cref="IRemoteCache.GetWithExpirationAsync{T}(string, CancellationToken)" />
        public ValueTask<CacheValueWithExpiration<TValue>> GetWithExpirationAsync<TValue>(
            CacheEntry<TValue> entry,
            CancellationToken cancellationToken = default
        ) =>
            Argument.IsNotNull(cache).GetWithExpirationAsync<TValue>(Argument.IsNotNull(entry).Name, cancellationToken);
    }

    extension<TValue>(ICache<TValue> cache)
    {
        /// <inheritdoc cref="ICache.GetOrAddAsync{T}(string, Func{CancellationToken, ValueTask{T}}, CacheEntryOptions, CancellationToken)" />
        public ValueTask<CacheValue<TValue>> GetOrAddAsync<TKey>(
            CacheEntry<TKey, TValue> entry,
            TKey key,
            Func<CancellationToken, ValueTask<TValue?>> factory,
            CacheEntryOptions options,
            CancellationToken cancellationToken = default
        )
            where TKey : notnull =>
            Argument
                .IsNotNull(cache)
                .GetOrAddAsync(Argument.IsNotNull(entry).GetKey(key), factory, options, cancellationToken);

        /// <inheritdoc cref="ICache.GetOrAddAsync{T}(string, Func{CacheFactoryContext{T}, CancellationToken, ValueTask{CacheFactoryResult{T}}}, CacheEntryOptions, CancellationToken)" />
        public ValueTask<CacheValue<TValue>> GetOrAddAsync<TKey>(
            CacheEntry<TKey, TValue> entry,
            TKey key,
            Func<CacheFactoryContext<TValue>, CancellationToken, ValueTask<CacheFactoryResult<TValue>>> factory,
            CacheEntryOptions options,
            CancellationToken cancellationToken = default
        )
            where TKey : notnull =>
            Argument
                .IsNotNull(cache)
                .GetOrAddAsync(Argument.IsNotNull(entry).GetKey(key), factory, options, cancellationToken);

        /// <inheritdoc cref="CacheDefaultEntryExtensions.GetOrAddAsync{T}(ICache, string, Func{CancellationToken, ValueTask{T}}, CancellationToken)" />
        public ValueTask<CacheValue<TValue>> GetOrAddAsync<TKey>(
            CacheEntry<TKey, TValue> entry,
            TKey key,
            Func<CancellationToken, ValueTask<TValue?>> factory,
            CancellationToken cancellationToken = default
        )
            where TKey : notnull =>
            Argument.IsNotNull(cache).GetOrAddAsync(Argument.IsNotNull(entry).GetKey(key), factory, cancellationToken);

        /// <inheritdoc cref="CacheDefaultEntryExtensions.GetOrAddAsync{T}(ICache, string, Func{CacheFactoryContext{T}, CancellationToken, ValueTask{CacheFactoryResult{T}}}, CancellationToken)" />
        public ValueTask<CacheValue<TValue>> GetOrAddAsync<TKey>(
            CacheEntry<TKey, TValue> entry,
            TKey key,
            Func<CacheFactoryContext<TValue>, CancellationToken, ValueTask<CacheFactoryResult<TValue>>> factory,
            CancellationToken cancellationToken = default
        )
            where TKey : notnull =>
            Argument.IsNotNull(cache).GetOrAddAsync(Argument.IsNotNull(entry).GetKey(key), factory, cancellationToken);

        /// <inheritdoc cref="ICache.GetAsync{T}(string, CancellationToken)" />
        public ValueTask<CacheValue<TValue>> GetAsync<TKey>(
            CacheEntry<TKey, TValue> entry,
            TKey key,
            CancellationToken cancellationToken = default
        )
            where TKey : notnull =>
            Argument.IsNotNull(cache).GetAsync(Argument.IsNotNull(entry).GetKey(key), cancellationToken);

        /// <inheritdoc cref="ICache.ExistsAsync(string, CancellationToken)" />
        public ValueTask<bool> ExistsAsync<TKey>(
            CacheEntry<TKey, TValue> entry,
            TKey key,
            CancellationToken cancellationToken = default
        )
            where TKey : notnull =>
            Argument.IsNotNull(cache).ExistsAsync(Argument.IsNotNull(entry).GetKey(key), cancellationToken);

        /// <inheritdoc cref="ICache.GetExpirationAsync(string, CancellationToken)" />
        public ValueTask<TimeSpan?> GetExpirationAsync<TKey>(
            CacheEntry<TKey, TValue> entry,
            TKey key,
            CancellationToken cancellationToken = default
        )
            where TKey : notnull =>
            Argument.IsNotNull(cache).GetExpirationAsync(Argument.IsNotNull(entry).GetKey(key), cancellationToken);

        /// <inheritdoc cref="ICache.UpsertAsync{T}(string, T, TimeSpan?, CancellationToken)" />
        public ValueTask<bool> UpsertAsync<TKey>(
            CacheEntry<TKey, TValue> entry,
            TKey key,
            TValue? value,
            TimeSpan? expiration,
            CancellationToken cancellationToken = default
        )
            where TKey : notnull =>
            Argument
                .IsNotNull(cache)
                .UpsertAsync(Argument.IsNotNull(entry).GetKey(key), value, expiration, cancellationToken);

        /// <inheritdoc cref="ICache.UpsertEntryAsync{T}(string, T, CacheEntryOptions, CancellationToken)" />
        public ValueTask<bool> UpsertEntryAsync<TKey>(
            CacheEntry<TKey, TValue> entry,
            TKey key,
            TValue? value,
            CacheEntryOptions options,
            CancellationToken cancellationToken = default
        )
            where TKey : notnull =>
            Argument
                .IsNotNull(cache)
                .UpsertEntryAsync(Argument.IsNotNull(entry).GetKey(key), value, options, cancellationToken);

        /// <inheritdoc cref="ICache.TryInsertAsync{T}(string, T, TimeSpan?, CancellationToken)" />
        public ValueTask<bool> TryInsertAsync<TKey>(
            CacheEntry<TKey, TValue> entry,
            TKey key,
            TValue? value,
            TimeSpan? expiration,
            CancellationToken cancellationToken = default
        )
            where TKey : notnull =>
            Argument
                .IsNotNull(cache)
                .TryInsertAsync(Argument.IsNotNull(entry).GetKey(key), value, expiration, cancellationToken);

        /// <inheritdoc cref="ICache.TryReplaceAsync{T}(string, T, TimeSpan?, CancellationToken)" />
        public ValueTask<bool> TryReplaceAsync<TKey>(
            CacheEntry<TKey, TValue> entry,
            TKey key,
            TValue? value,
            TimeSpan? expiration,
            CancellationToken cancellationToken = default
        )
            where TKey : notnull =>
            Argument
                .IsNotNull(cache)
                .TryReplaceAsync(Argument.IsNotNull(entry).GetKey(key), value, expiration, cancellationToken);

        /// <inheritdoc cref="ICache.TryReplaceIfEqualAsync{T}(string, T, T, TimeSpan?, CancellationToken)" />
        public ValueTask<bool> TryReplaceIfEqualAsync<TKey>(
            CacheEntry<TKey, TValue> entry,
            TKey key,
            TValue? expected,
            TValue? value,
            TimeSpan? expiration,
            CancellationToken cancellationToken = default
        )
            where TKey : notnull =>
            Argument
                .IsNotNull(cache)
                .TryReplaceIfEqualAsync(
                    Argument.IsNotNull(entry).GetKey(key),
                    expected,
                    value,
                    expiration,
                    cancellationToken
                );

        /// <inheritdoc cref="ICache.RefreshAsync(string, CancellationToken)" />
        public ValueTask RefreshAsync<TKey>(
            CacheEntry<TKey, TValue> entry,
            TKey key,
            CancellationToken cancellationToken = default
        )
            where TKey : notnull =>
            Argument.IsNotNull(cache).RefreshAsync(Argument.IsNotNull(entry).GetKey(key), cancellationToken);

        /// <inheritdoc cref="ICache.ExpireAsync(string, CancellationToken)" />
        public ValueTask<bool> ExpireAsync<TKey>(
            CacheEntry<TKey, TValue> entry,
            TKey key,
            CancellationToken cancellationToken = default
        )
            where TKey : notnull =>
            Argument.IsNotNull(cache).ExpireAsync(Argument.IsNotNull(entry).GetKey(key), cancellationToken);

        /// <inheritdoc cref="ICache.RemoveAsync(string, CancellationToken)" />
        public ValueTask<bool> RemoveAsync<TKey>(
            CacheEntry<TKey, TValue> entry,
            TKey key,
            CancellationToken cancellationToken = default
        )
            where TKey : notnull =>
            Argument.IsNotNull(cache).RemoveAsync(Argument.IsNotNull(entry).GetKey(key), cancellationToken);

        /// <inheritdoc cref="ICache.RemoveIfEqualAsync{T}(string, T, CancellationToken)" />
        public ValueTask<bool> RemoveIfEqualAsync<TKey>(
            CacheEntry<TKey, TValue> entry,
            TKey key,
            TValue? expected,
            CancellationToken cancellationToken = default
        )
            where TKey : notnull =>
            Argument
                .IsNotNull(cache)
                .RemoveIfEqualAsync(Argument.IsNotNull(entry).GetKey(key), expected, cancellationToken);

        /// <inheritdoc cref="ICache.SetAddAsync{T}(string, IEnumerable{T}, TimeSpan?, CancellationToken)" />
        public ValueTask<long> SetAddAsync<TKey>(
            CacheEntry<TKey, TValue> entry,
            TKey key,
            IEnumerable<TValue> value,
            TimeSpan? expiration,
            CancellationToken cancellationToken = default
        )
            where TKey : notnull =>
            Argument
                .IsNotNull(cache)
                .SetAddAsync(Argument.IsNotNull(entry).GetKey(key), value, expiration, cancellationToken);

        /// <inheritdoc cref="ICache.SetRemoveAsync{T}(string, IEnumerable{T}, TimeSpan?, CancellationToken)" />
        public ValueTask<long> SetRemoveAsync<TKey>(
            CacheEntry<TKey, TValue> entry,
            TKey key,
            IEnumerable<TValue> value,
            TimeSpan? expiration,
            CancellationToken cancellationToken = default
        )
            where TKey : notnull =>
            Argument
                .IsNotNull(cache)
                .SetRemoveAsync(Argument.IsNotNull(entry).GetKey(key), value, expiration, cancellationToken);

        /// <inheritdoc cref="ICache.GetSetAsync{T}(string, int, int, CancellationToken)" />
        public ValueTask<CacheValue<ICollection<TValue>>> GetSetAsync<TKey>(
            CacheEntry<TKey, TValue> entry,
            TKey key,
            int pageIndex = 1,
            int pageSize = 100,
            CancellationToken cancellationToken = default
        )
            where TKey : notnull =>
            Argument
                .IsNotNull(cache)
                .GetSetAsync(Argument.IsNotNull(entry).GetKey(key), pageIndex, pageSize, cancellationToken);

        /// <inheritdoc cref="ICache.GetAllSetMembersAsync{T}(string, CancellationToken)" />
        public ValueTask<CacheValue<ICollection<TValue>>> GetAllSetMembersAsync<TKey>(
            CacheEntry<TKey, TValue> entry,
            TKey key,
            CancellationToken cancellationToken = default
        )
            where TKey : notnull =>
            Argument.IsNotNull(cache).GetAllSetMembersAsync(Argument.IsNotNull(entry).GetKey(key), cancellationToken);

        /// <inheritdoc cref="ICache.GetOrAddAsync{T}(string, Func{CancellationToken, ValueTask{T}}, CacheEntryOptions, CancellationToken)" />
        public ValueTask<CacheValue<TValue>> GetOrAddAsync(
            CacheEntry<TValue> entry,
            Func<CancellationToken, ValueTask<TValue?>> factory,
            CacheEntryOptions options,
            CancellationToken cancellationToken = default
        ) =>
            Argument
                .IsNotNull(cache)
                .GetOrAddAsync(Argument.IsNotNull(entry).Name, factory, options, cancellationToken);

        /// <inheritdoc cref="ICache.GetOrAddAsync{T}(string, Func{CacheFactoryContext{T}, CancellationToken, ValueTask{CacheFactoryResult{T}}}, CacheEntryOptions, CancellationToken)" />
        public ValueTask<CacheValue<TValue>> GetOrAddAsync(
            CacheEntry<TValue> entry,
            Func<CacheFactoryContext<TValue>, CancellationToken, ValueTask<CacheFactoryResult<TValue>>> factory,
            CacheEntryOptions options,
            CancellationToken cancellationToken = default
        ) =>
            Argument
                .IsNotNull(cache)
                .GetOrAddAsync(Argument.IsNotNull(entry).Name, factory, options, cancellationToken);

        /// <inheritdoc cref="CacheDefaultEntryExtensions.GetOrAddAsync{T}(ICache, string, Func{CancellationToken, ValueTask{T}}, CancellationToken)" />
        public ValueTask<CacheValue<TValue>> GetOrAddAsync(
            CacheEntry<TValue> entry,
            Func<CancellationToken, ValueTask<TValue?>> factory,
            CancellationToken cancellationToken = default
        ) => Argument.IsNotNull(cache).GetOrAddAsync(Argument.IsNotNull(entry).Name, factory, cancellationToken);

        /// <inheritdoc cref="CacheDefaultEntryExtensions.GetOrAddAsync{T}(ICache, string, Func{CacheFactoryContext{T}, CancellationToken, ValueTask{CacheFactoryResult{T}}}, CancellationToken)" />
        public ValueTask<CacheValue<TValue>> GetOrAddAsync(
            CacheEntry<TValue> entry,
            Func<CacheFactoryContext<TValue>, CancellationToken, ValueTask<CacheFactoryResult<TValue>>> factory,
            CancellationToken cancellationToken = default
        ) => Argument.IsNotNull(cache).GetOrAddAsync(Argument.IsNotNull(entry).Name, factory, cancellationToken);

        /// <inheritdoc cref="ICache.GetAsync{T}(string, CancellationToken)" />
        public ValueTask<CacheValue<TValue>> GetAsync(
            CacheEntry<TValue> entry,
            CancellationToken cancellationToken = default
        ) => Argument.IsNotNull(cache).GetAsync(Argument.IsNotNull(entry).Name, cancellationToken);

        /// <inheritdoc cref="ICache.ExistsAsync(string, CancellationToken)" />
        public ValueTask<bool> ExistsAsync(CacheEntry<TValue> entry, CancellationToken cancellationToken = default) =>
            Argument.IsNotNull(cache).ExistsAsync(Argument.IsNotNull(entry).Name, cancellationToken);

        /// <inheritdoc cref="ICache.GetExpirationAsync(string, CancellationToken)" />
        public ValueTask<TimeSpan?> GetExpirationAsync(
            CacheEntry<TValue> entry,
            CancellationToken cancellationToken = default
        ) => Argument.IsNotNull(cache).GetExpirationAsync(Argument.IsNotNull(entry).Name, cancellationToken);

        /// <inheritdoc cref="ICache.UpsertAsync{T}(string, T, TimeSpan?, CancellationToken)" />
        public ValueTask<bool> UpsertAsync(
            CacheEntry<TValue> entry,
            TValue? value,
            TimeSpan? expiration,
            CancellationToken cancellationToken = default
        ) =>
            Argument.IsNotNull(cache).UpsertAsync(Argument.IsNotNull(entry).Name, value, expiration, cancellationToken);

        /// <inheritdoc cref="ICache.UpsertEntryAsync{T}(string, T, CacheEntryOptions, CancellationToken)" />
        public ValueTask<bool> UpsertEntryAsync(
            CacheEntry<TValue> entry,
            TValue? value,
            CacheEntryOptions options,
            CancellationToken cancellationToken = default
        ) =>
            Argument
                .IsNotNull(cache)
                .UpsertEntryAsync(Argument.IsNotNull(entry).Name, value, options, cancellationToken);

        /// <inheritdoc cref="ICache.TryInsertAsync{T}(string, T, TimeSpan?, CancellationToken)" />
        public ValueTask<bool> TryInsertAsync(
            CacheEntry<TValue> entry,
            TValue? value,
            TimeSpan? expiration,
            CancellationToken cancellationToken = default
        ) =>
            Argument
                .IsNotNull(cache)
                .TryInsertAsync(Argument.IsNotNull(entry).Name, value, expiration, cancellationToken);

        /// <inheritdoc cref="ICache.TryReplaceAsync{T}(string, T, TimeSpan?, CancellationToken)" />
        public ValueTask<bool> TryReplaceAsync(
            CacheEntry<TValue> entry,
            TValue? value,
            TimeSpan? expiration,
            CancellationToken cancellationToken = default
        ) =>
            Argument
                .IsNotNull(cache)
                .TryReplaceAsync(Argument.IsNotNull(entry).Name, value, expiration, cancellationToken);

        /// <inheritdoc cref="ICache.TryReplaceIfEqualAsync{T}(string, T, T, TimeSpan?, CancellationToken)" />
        public ValueTask<bool> TryReplaceIfEqualAsync(
            CacheEntry<TValue> entry,
            TValue? expected,
            TValue? value,
            TimeSpan? expiration,
            CancellationToken cancellationToken = default
        ) =>
            Argument
                .IsNotNull(cache)
                .TryReplaceIfEqualAsync(Argument.IsNotNull(entry).Name, expected, value, expiration, cancellationToken);

        /// <inheritdoc cref="ICache.RefreshAsync(string, CancellationToken)" />
        public ValueTask RefreshAsync(CacheEntry<TValue> entry, CancellationToken cancellationToken = default) =>
            Argument.IsNotNull(cache).RefreshAsync(Argument.IsNotNull(entry).Name, cancellationToken);

        /// <inheritdoc cref="ICache.ExpireAsync(string, CancellationToken)" />
        public ValueTask<bool> ExpireAsync(CacheEntry<TValue> entry, CancellationToken cancellationToken = default) =>
            Argument.IsNotNull(cache).ExpireAsync(Argument.IsNotNull(entry).Name, cancellationToken);

        /// <inheritdoc cref="ICache.RemoveAsync(string, CancellationToken)" />
        public ValueTask<bool> RemoveAsync(CacheEntry<TValue> entry, CancellationToken cancellationToken = default) =>
            Argument.IsNotNull(cache).RemoveAsync(Argument.IsNotNull(entry).Name, cancellationToken);

        /// <inheritdoc cref="ICache.RemoveIfEqualAsync{T}(string, T, CancellationToken)" />
        public ValueTask<bool> RemoveIfEqualAsync(
            CacheEntry<TValue> entry,
            TValue? expected,
            CancellationToken cancellationToken = default
        ) => Argument.IsNotNull(cache).RemoveIfEqualAsync(Argument.IsNotNull(entry).Name, expected, cancellationToken);

        /// <inheritdoc cref="ICache.SetAddAsync{T}(string, IEnumerable{T}, TimeSpan?, CancellationToken)" />
        public ValueTask<long> SetAddAsync(
            CacheEntry<TValue> entry,
            IEnumerable<TValue> value,
            TimeSpan? expiration,
            CancellationToken cancellationToken = default
        ) =>
            Argument.IsNotNull(cache).SetAddAsync(Argument.IsNotNull(entry).Name, value, expiration, cancellationToken);

        /// <inheritdoc cref="ICache.SetRemoveAsync{T}(string, IEnumerable{T}, TimeSpan?, CancellationToken)" />
        public ValueTask<long> SetRemoveAsync(
            CacheEntry<TValue> entry,
            IEnumerable<TValue> value,
            TimeSpan? expiration,
            CancellationToken cancellationToken = default
        ) =>
            Argument
                .IsNotNull(cache)
                .SetRemoveAsync(Argument.IsNotNull(entry).Name, value, expiration, cancellationToken);

        /// <inheritdoc cref="ICache.GetSetAsync{T}(string, int, int, CancellationToken)" />
        public ValueTask<CacheValue<ICollection<TValue>>> GetSetAsync(
            CacheEntry<TValue> entry,
            int pageIndex = 1,
            int pageSize = 100,
            CancellationToken cancellationToken = default
        ) =>
            Argument
                .IsNotNull(cache)
                .GetSetAsync(Argument.IsNotNull(entry).Name, pageIndex, pageSize, cancellationToken);

        /// <inheritdoc cref="ICache.GetAllSetMembersAsync{T}(string, CancellationToken)" />
        public ValueTask<CacheValue<ICollection<TValue>>> GetAllSetMembersAsync(
            CacheEntry<TValue> entry,
            CancellationToken cancellationToken = default
        ) => Argument.IsNotNull(cache).GetAllSetMembersAsync(Argument.IsNotNull(entry).Name, cancellationToken);

        /// <summary>Reads several values of one entry in one call.</summary>
        /// <returns>The value found or missed for each key, under the key the caller passed.</returns>
        public async ValueTask<IDictionary<TKey, CacheValue<TValue>>> GetAllAsync<TKey>(
            CacheEntry<TKey, TValue> entry,
            IEnumerable<TKey> keys,
            CancellationToken cancellationToken = default
        )
            where TKey : notnull
        {
            Argument.IsNotNull(cache);

            var stored = _GetStoredKeys(entry, keys);
            var values = await cache.GetAllAsync(stored.Keys, cancellationToken).ConfigureAwait(false);
            var result = new Dictionary<TKey, CacheValue<TValue>>(values.Count);

            foreach (var (storedKey, value) in values)
            {
                result[stored[storedKey]] = value;
            }

            return result;
        }

        /// <inheritdoc cref="ICache.UpsertAllAsync{T}(IDictionary{string, T}, TimeSpan?, CancellationToken)" />
        public ValueTask<int> UpsertAllAsync<TKey>(
            CacheEntry<TKey, TValue> entry,
            IReadOnlyDictionary<TKey, TValue> values,
            TimeSpan? expiration,
            CancellationToken cancellationToken = default
        )
            where TKey : notnull =>
            Argument.IsNotNull(cache).UpsertAllAsync(_GetStoredValues(entry, values), expiration, cancellationToken);

        /// <inheritdoc cref="ICache.TryInsertAllAsync{T}(IDictionary{string, T}, TimeSpan?, CancellationToken)" />
        public ValueTask<int> TryInsertAllAsync<TKey>(
            CacheEntry<TKey, TValue> entry,
            IReadOnlyDictionary<TKey, TValue> values,
            TimeSpan? expiration,
            CancellationToken cancellationToken = default
        )
            where TKey : notnull =>
            Argument.IsNotNull(cache).TryInsertAllAsync(_GetStoredValues(entry, values), expiration, cancellationToken);

        /// <inheritdoc cref="ICache.RemoveAllAsync(IEnumerable{string}, CancellationToken)" />
        public ValueTask<int> RemoveAllAsync<TKey>(
            CacheEntry<TKey, TValue> entry,
            IEnumerable<TKey> keys,
            CancellationToken cancellationToken = default
        )
            where TKey : notnull =>
            Argument.IsNotNull(cache).RemoveAllAsync(_GetStoredKeys(entry, keys).Keys, cancellationToken);
    }

    extension(ICache<long> cache)
    {
        /// <inheritdoc cref="ICache.IncrementAsync(string, long, TimeSpan?, CancellationToken)" />
        public ValueTask<long> IncrementAsync<TKey>(
            CacheEntry<TKey, long> entry,
            TKey key,
            long amount,
            TimeSpan? expiration,
            CancellationToken cancellationToken = default
        )
            where TKey : notnull =>
            Argument
                .IsNotNull(cache)
                .IncrementAsync(Argument.IsNotNull(entry).GetKey(key), amount, expiration, cancellationToken);

        /// <inheritdoc cref="ICache.SetIfHigherAsync(string, long, TimeSpan?, CancellationToken)" />
        public ValueTask<long> SetIfHigherAsync<TKey>(
            CacheEntry<TKey, long> entry,
            TKey key,
            long value,
            TimeSpan? expiration,
            CancellationToken cancellationToken = default
        )
            where TKey : notnull =>
            Argument
                .IsNotNull(cache)
                .SetIfHigherAsync(Argument.IsNotNull(entry).GetKey(key), value, expiration, cancellationToken);

        /// <inheritdoc cref="ICache.SetIfLowerAsync(string, long, TimeSpan?, CancellationToken)" />
        public ValueTask<long> SetIfLowerAsync<TKey>(
            CacheEntry<TKey, long> entry,
            TKey key,
            long value,
            TimeSpan? expiration,
            CancellationToken cancellationToken = default
        )
            where TKey : notnull =>
            Argument
                .IsNotNull(cache)
                .SetIfLowerAsync(Argument.IsNotNull(entry).GetKey(key), value, expiration, cancellationToken);

        /// <inheritdoc cref="ICache.IncrementAsync(string, long, TimeSpan?, CancellationToken)" />
        public ValueTask<long> IncrementAsync(
            CacheEntry<long> entry,
            long amount,
            TimeSpan? expiration,
            CancellationToken cancellationToken = default
        ) =>
            Argument
                .IsNotNull(cache)
                .IncrementAsync(Argument.IsNotNull(entry).Name, amount, expiration, cancellationToken);

        /// <inheritdoc cref="ICache.SetIfHigherAsync(string, long, TimeSpan?, CancellationToken)" />
        public ValueTask<long> SetIfHigherAsync(
            CacheEntry<long> entry,
            long value,
            TimeSpan? expiration,
            CancellationToken cancellationToken = default
        ) =>
            Argument
                .IsNotNull(cache)
                .SetIfHigherAsync(Argument.IsNotNull(entry).Name, value, expiration, cancellationToken);

        /// <inheritdoc cref="ICache.SetIfLowerAsync(string, long, TimeSpan?, CancellationToken)" />
        public ValueTask<long> SetIfLowerAsync(
            CacheEntry<long> entry,
            long value,
            TimeSpan? expiration,
            CancellationToken cancellationToken = default
        ) =>
            Argument
                .IsNotNull(cache)
                .SetIfLowerAsync(Argument.IsNotNull(entry).Name, value, expiration, cancellationToken);
    }

    extension(ICache<double> cache)
    {
        /// <inheritdoc cref="ICache.IncrementAsync(string, double, TimeSpan?, CancellationToken)" />
        public ValueTask<double> IncrementAsync<TKey>(
            CacheEntry<TKey, double> entry,
            TKey key,
            double amount,
            TimeSpan? expiration,
            CancellationToken cancellationToken = default
        )
            where TKey : notnull =>
            Argument
                .IsNotNull(cache)
                .IncrementAsync(Argument.IsNotNull(entry).GetKey(key), amount, expiration, cancellationToken);

        /// <inheritdoc cref="ICache.SetIfHigherAsync(string, double, TimeSpan?, CancellationToken)" />
        public ValueTask<double> SetIfHigherAsync<TKey>(
            CacheEntry<TKey, double> entry,
            TKey key,
            double value,
            TimeSpan? expiration,
            CancellationToken cancellationToken = default
        )
            where TKey : notnull =>
            Argument
                .IsNotNull(cache)
                .SetIfHigherAsync(Argument.IsNotNull(entry).GetKey(key), value, expiration, cancellationToken);

        /// <inheritdoc cref="ICache.SetIfLowerAsync(string, double, TimeSpan?, CancellationToken)" />
        public ValueTask<double> SetIfLowerAsync<TKey>(
            CacheEntry<TKey, double> entry,
            TKey key,
            double value,
            TimeSpan? expiration,
            CancellationToken cancellationToken = default
        )
            where TKey : notnull =>
            Argument
                .IsNotNull(cache)
                .SetIfLowerAsync(Argument.IsNotNull(entry).GetKey(key), value, expiration, cancellationToken);

        /// <inheritdoc cref="ICache.IncrementAsync(string, double, TimeSpan?, CancellationToken)" />
        public ValueTask<double> IncrementAsync(
            CacheEntry<double> entry,
            double amount,
            TimeSpan? expiration,
            CancellationToken cancellationToken = default
        ) =>
            Argument
                .IsNotNull(cache)
                .IncrementAsync(Argument.IsNotNull(entry).Name, amount, expiration, cancellationToken);

        /// <inheritdoc cref="ICache.SetIfHigherAsync(string, double, TimeSpan?, CancellationToken)" />
        public ValueTask<double> SetIfHigherAsync(
            CacheEntry<double> entry,
            double value,
            TimeSpan? expiration,
            CancellationToken cancellationToken = default
        ) =>
            Argument
                .IsNotNull(cache)
                .SetIfHigherAsync(Argument.IsNotNull(entry).Name, value, expiration, cancellationToken);

        /// <inheritdoc cref="ICache.SetIfLowerAsync(string, double, TimeSpan?, CancellationToken)" />
        public ValueTask<double> SetIfLowerAsync(
            CacheEntry<double> entry,
            double value,
            TimeSpan? expiration,
            CancellationToken cancellationToken = default
        ) =>
            Argument
                .IsNotNull(cache)
                .SetIfLowerAsync(Argument.IsNotNull(entry).Name, value, expiration, cancellationToken);
    }

    /// <summary>Maps each stored key back to the key it was formed from, which also drops repeated keys.</summary>
    private static Dictionary<string, TKey> _GetStoredKeys<TKey, TValue>(
        CacheEntry<TKey, TValue> entry,
        IEnumerable<TKey> keys
    )
        where TKey : notnull
    {
        Argument.IsNotNull(entry);
        Argument.IsNotNull(keys);

        var stored = new Dictionary<string, TKey>(StringComparer.Ordinal);

        foreach (var key in keys)
        {
            stored[entry.GetKey(key)] = key;
        }

        return stored;
    }

    private static Dictionary<string, TValue> _GetStoredValues<TKey, TValue>(
        CacheEntry<TKey, TValue> entry,
        IReadOnlyDictionary<TKey, TValue> values
    )
        where TKey : notnull
    {
        Argument.IsNotNull(entry);
        Argument.IsNotNull(values);

        var stored = new Dictionary<string, TValue>(values.Count, StringComparer.Ordinal);

        foreach (var (key, value) in values)
        {
            stored[entry.GetKey(key)] = value;
        }

        return stored;
    }
}
