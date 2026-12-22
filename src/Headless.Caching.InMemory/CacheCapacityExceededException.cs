// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Caching;

/// <summary>
/// Thrown when <see cref="InMemoryCacheOptions.CapacityPolicy"/> is
/// <see cref="InMemoryCacheCapacityPolicy.RejectNewEntries"/> and a write needs more room than live entries leave under
/// <see cref="InMemoryCacheOptions.MaxItems"/> or <see cref="InMemoryCacheOptions.MaxMemorySize"/>. The refused entry is
/// not stored and no live entry is evicted. The message never carries the cache key.
/// </summary>
[PublicAPI]
public sealed class CacheCapacityExceededException : Exception
{
    /// <summary>Initializes a new instance of the <see cref="CacheCapacityExceededException"/> class.</summary>
    public CacheCapacityExceededException() { }

    /// <summary>Initializes a new instance of the <see cref="CacheCapacityExceededException"/> class with a message.</summary>
    /// <param name="message">The exception message.</param>
    public CacheCapacityExceededException(string message)
        : base(message) { }

    /// <summary>Initializes a new instance of the <see cref="CacheCapacityExceededException"/> class with a message and inner exception.</summary>
    /// <param name="message">The exception message.</param>
    /// <param name="innerException">The exception that is the cause of this exception.</param>
    public CacheCapacityExceededException(string message, Exception innerException)
        : base(message, innerException) { }
}
