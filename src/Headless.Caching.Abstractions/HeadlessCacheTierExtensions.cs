// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;

namespace Headless.Caching;

/// <summary>
/// Checks that a cache is one store, for features whose state must read and write the shared tier directly: atomic
/// counters, compare-and-swap records, and anything an operator reads or deletes.
/// </summary>
[PublicAPI]
public static class HeadlessCacheTierExtensions
{
    extension(ICache cache)
    {
        /// <summary>
        /// Returns the cache when it is an <see cref="IRemoteCache"/> or an <see cref="IInMemoryCache"/>, and throws
        /// for any other cache, such as a hybrid.
        /// </summary>
        /// <remarks>
        /// A multi-tier (hybrid) cache answers reads from a local copy that can lag other replicas' writes to the
        /// shared tier. It also turns a failed remote read into a miss, and reports a remote removal it could only
        /// queue for replay as done. State that must be exact sees none of those failures through it. The tier
        /// markers are how a cache says it is one store.
        /// </remarks>
        /// <param name="selection">
        /// How the caller chose the cache, as the start of a sentence, such as <c>The default cache</c>.
        /// </param>
        /// <param name="requiredBy">What needs the single-tier cache, such as <c>Attempt limiter counters</c>.</param>
        /// <param name="cacheNameOption">
        /// The option that picks a named cache, such as <c>AttemptLimiterOptions.CacheName</c>; the error tells the
        /// reader to set it to the remote instance.
        /// </param>
        /// <returns>The same cache.</returns>
        /// <exception cref="InvalidOperationException">The cache is neither an <see cref="IRemoteCache"/> nor an <see cref="IInMemoryCache"/>.</exception>
        public ICache RequireSingleTier(string selection, string requiredBy, string cacheNameOption)
        {
            Argument.IsNotNull(cache);
            Argument.IsNotNullOrWhiteSpace(selection);
            Argument.IsNotNullOrWhiteSpace(requiredBy);
            Argument.IsNotNullOrWhiteSpace(cacheNameOption);

            if (cache is IRemoteCache or IInMemoryCache)
            {
                return cache;
            }

            throw new InvalidOperationException(
                $"{selection} ({cache.GetType().Name}) is neither an {nameof(IRemoteCache)} nor an "
                    + $"{nameof(IInMemoryCache)}. {requiredBy} need a single-tier cache, because a hybrid cache serves "
                    + "reads from a local copy that lags the shared tier and hides remote failures. Set "
                    + $"{cacheNameOption} to the remote (Redis) instance, such as the one "
                    + "HybridCacheOptions.RemoteCacheName names."
            );
        }
    }
}
