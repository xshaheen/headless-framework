// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.Primitives.Internal;

namespace Headless.Caching;

/// <summary>
/// Names one family of cache entries and fixes its key type and value type, so a reader and a writer cannot disagree.
/// Declare it once in a <c>static readonly</c> field and pass it to the cache with a key:
/// <c>cache.GetAsync(BookCache.Details, bookId, cancellationToken)</c>.
/// </summary>
/// <remarks>
/// <para>
/// The stored key is <c>"{name}:{key}"</c> in the invariant culture. A string is used as is, a number, <see cref="Guid" />,
/// or enum in its default form, a date or time in its round-trip form, and a generated ID as its underlying value. A
/// <c>:</c> or <c>%</c> inside the key is written as <c>%3A</c> or <c>%25</c>, so two different keys never share an entry.
/// </para>
/// <para>
/// The cache adds its own prefix, and a tenant-scoped <see cref="ICache{T}" /> adds the tenant, exactly as for a string key.
/// </para>
/// </remarks>
/// <typeparam name="TKey">
/// The key: a <see cref="string" />, a generated ID, or a type that implements <see cref="ISpanFormattable" />. Any other
/// type needs the constructor that takes a function.
/// </typeparam>
/// <typeparam name="TValue">The cached value, or the member type when the entry holds a set.</typeparam>
[PublicAPI]
public sealed class CacheEntry<TKey, TValue>
    where TKey : notnull
{
    private readonly KeyFormatter<TKey> _formatter;

    /// <summary>Declares the entry for a key type that has a text form of its own.</summary>
    /// <param name="name">The name every key of the entry starts with. It may contain <c>:</c>.</param>
    /// <exception cref="ArgumentNullException"><paramref name="name" /> is <see langword="null" />.</exception>
    /// <exception cref="ArgumentException">
    /// <paramref name="name" /> is empty or whitespace, or <typeparamref name="TKey" /> needs a function to format it.
    /// </exception>
    public CacheEntry(string name)
    {
        _formatter = new KeyFormatter<TKey>(name, formatKey: null);
    }

    /// <summary>Declares the entry for a composite key.</summary>
    /// <param name="name">The name every key of the entry starts with. It may contain <c>:</c>.</param>
    /// <param name="formatKey">
    /// Writes the key, such as <c>key =&gt; $"{key.Country}/{key.City}"</c>. It runs in the invariant culture. Two
    /// different keys must give two different strings, so use a separator that no part can contain.
    /// </param>
    /// <exception cref="ArgumentNullException">An argument is <see langword="null" />.</exception>
    /// <exception cref="ArgumentException"><paramref name="name" /> is empty or whitespace.</exception>
    public CacheEntry(string name, Func<TKey, string> formatKey)
    {
        _formatter = new KeyFormatter<TKey>(name, Argument.IsNotNull(formatKey));
    }

    /// <summary>Gets the name every key of the entry starts with.</summary>
    public string Name => _formatter.Name;

    /// <summary>
    /// Forms the string key, for a call that takes strings only, such as
    /// <c>cache.RemoveAllAsync(ids.Select(BookCache.Details.GetKey))</c>.
    /// </summary>
    /// <param name="key">The key of one entry.</param>
    /// <returns><c>"{name}:{key}"</c>, without the prefix the cache adds.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="key" /> is <see langword="null" />.</exception>
    /// <exception cref="ArgumentException"><paramref name="key" /> is empty or whitespace.</exception>
    public string GetKey(TKey key)
    {
        return _formatter.Format(key);
    }
}

/// <summary>
/// Names one cache entry that takes no key and fixes its value type. Declare it once in a <c>static readonly</c> field
/// and pass it to the cache: <c>cache.GetAsync(BookCache.Featured, cancellationToken)</c>.
/// </summary>
/// <remarks>The stored key is the name, before the prefix or tenant the cache adds.</remarks>
/// <typeparam name="TValue">The cached value, or the member type when the entry holds a set.</typeparam>
/// <param name="name">
/// The stored key. It cannot contain <c>:</c>, which would make it the key of a <see cref="CacheEntry{TKey, TValue}" />.
/// </param>
/// <exception cref="ArgumentNullException"><paramref name="name" /> is <see langword="null" />.</exception>
/// <exception cref="ArgumentException">
/// <paramref name="name" /> is empty or whitespace, or contains <c>:</c>.
/// </exception>
[PublicAPI]
public sealed class CacheEntry<TValue>(string name)
{
    /// <summary>Gets the stored key.</summary>
    public string Name { get; } = KeyNames.EnsureWithoutPart(name);
}
