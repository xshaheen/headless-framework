// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.Primitives.Internal;

namespace Headless.DistributedLocks;

/// <summary>
/// Names one family of locks and fixes the type of what they protect, so every caller that locks one thing forms the
/// same resource. Declare it once in a <c>static readonly</c> field and pass it with the key:
/// <c>locks.AcquireAsync(WalletLocks.Balance, walletId, cancellationToken: ct)</c>.
/// </summary>
/// <remarks>
/// <para>
/// The resource is <c>"{name}:{key}"</c> in the invariant culture. A string is used as is, a number, <see cref="Guid" />,
/// or enum in its default form, a date or time in its round-trip form, and a generated ID as its underlying value. A
/// <c>:</c> or <c>%</c> inside the key is written as <c>%3A</c> or <c>%25</c>, so two different keys never share a lock.
/// The provider adds its own key prefix later, exactly as for a string resource.
/// </para>
/// <para>
/// Renaming a key changes the resource, so during a rolling deployment the old and new versions do not exclude each other
/// until every node runs the new name.
/// </para>
/// </remarks>
/// <typeparam name="TKey">
/// The key: a <see cref="string" />, a generated ID, or a type that implements <see cref="ISpanFormattable" />. Any other
/// type needs the constructor that takes a function.
/// </typeparam>
[PublicAPI]
public sealed class LockKey<TKey>
    where TKey : notnull
{
    private readonly KeyFormatter<TKey> _formatter;

    /// <summary>Declares the lock for a key type that has a text form of its own.</summary>
    /// <param name="name">The name every resource of the family starts with. It may contain <c>:</c>.</param>
    /// <exception cref="ArgumentNullException"><paramref name="name" /> is <see langword="null" />.</exception>
    /// <exception cref="ArgumentException">
    /// <paramref name="name" /> is empty or whitespace, or <typeparamref name="TKey" /> needs a function to format it.
    /// </exception>
    public LockKey(string name)
    {
        _formatter = new KeyFormatter<TKey>(name, formatKey: null);
    }

    /// <summary>Declares the lock for a composite key.</summary>
    /// <param name="name">The name every resource of the family starts with. It may contain <c>:</c>.</param>
    /// <param name="formatKey">
    /// Writes the key, such as <c>key =&gt; $"{key.Kind}/{key.FileHash}"</c>. It runs in the invariant culture. Two
    /// different keys must give two different strings, so use a separator that no part can contain.
    /// </param>
    /// <exception cref="ArgumentNullException">An argument is <see langword="null" />.</exception>
    /// <exception cref="ArgumentException"><paramref name="name" /> is empty or whitespace.</exception>
    public LockKey(string name, Func<TKey, string> formatKey)
    {
        _formatter = new KeyFormatter<TKey>(name, Argument.IsNotNull(formatKey));
    }

    /// <summary>Gets the name every resource of the family starts with.</summary>
    public string Name => _formatter.Name;

    /// <summary>
    /// Forms the resource, for a call that takes several resources at once, such as
    /// <c>unit.TransactionLocks.AcquireAllAsync([WalletLocks.Balance.GetResource(from), WalletLocks.Balance.GetResource(to)])</c>.
    /// </summary>
    /// <param name="key">The key of what the lock protects.</param>
    /// <returns><c>"{name}:{key}"</c>, without the prefix the provider adds.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="key" /> is <see langword="null" />.</exception>
    /// <exception cref="ArgumentException"><paramref name="key" /> is empty or whitespace.</exception>
    public string GetResource(TKey key)
    {
        return _formatter.Format(key);
    }
}

/// <summary>
/// Names one lock that takes no key, such as one seeding run for the whole system. Declare it once in a
/// <c>static readonly</c> field and pass it to the lock provider.
/// </summary>
/// <remarks>The resource is the name, before the prefix the provider adds.</remarks>
/// <param name="name">
/// The resource. It cannot contain <c>:</c>, which would make it the resource of a <see cref="LockKey{TKey}" />.
/// </param>
/// <exception cref="ArgumentNullException"><paramref name="name" /> is <see langword="null" />.</exception>
/// <exception cref="ArgumentException">
/// <paramref name="name" /> is empty or whitespace, or contains <c>:</c>.
/// </exception>
[PublicAPI]
public sealed class LockKey(string name)
{
    /// <summary>Gets the resource.</summary>
    public string Name { get; } = KeyNames.EnsureWithoutPart(name);
}
