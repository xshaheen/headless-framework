// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;

#pragma warning disable CA2225 // Named From* methods live on the non-generic CollectionEnvelope factory class so callers get type inference.
namespace Headless.Primitives;

/// <summary>
/// Response envelope that wraps an unpaged read-only collection of <typeparamref name="T"/> items.
/// Serializes as <c>{ "items": [...] }</c> so APIs avoid returning raw top-level JSON arrays.
/// A <see langword="null"/> source coerces to an empty collection.
/// </summary>
/// <typeparam name="T">The element type of the collection.</typeparam>
/// <param name="Items">The wrapped collection; never <see langword="null"/>.</param>
[PublicAPI]
public sealed record CollectionEnvelope<T>(IReadOnlyCollection<T> Items)
{
    /// <summary>The wrapped collection; never <see langword="null"/>.</summary>
    public IReadOnlyCollection<T> Items
    {
        get;
        init => field = value ?? [];
    } = Items ?? [];

    /// <summary>Projects each item to a new form.</summary>
    /// <typeparam name="TOutput">The projected item type.</typeparam>
    /// <param name="map">The projection applied to each item.</param>
    /// <returns>A new <see cref="CollectionEnvelope{TOutput}"/> with the projected items.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="map"/> is <see langword="null"/>.</exception>
    public CollectionEnvelope<TOutput> Select<TOutput>(Func<T, TOutput> map)
    {
        Argument.IsNotNull(map);

        return Items.Count == 0 ? CollectionEnvelope.Empty<TOutput>() : new([.. Items.Select(map)]);
    }

    /// <summary>Filters the items by <paramref name="predicate"/>.</summary>
    /// <param name="predicate">The filter applied to each item.</param>
    /// <returns>A new <see cref="CollectionEnvelope{T}"/> containing only the matching items.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="predicate"/> is <see langword="null"/>.</exception>
    public CollectionEnvelope<T> Where(Func<T, bool> predicate)
    {
        Argument.IsNotNull(predicate);

        if (Items.Count == 0)
        {
            return CollectionEnvelope.Empty<T>();
        }

        var filtered = Items.Where(predicate).ToList();

        return filtered.Count == 0 ? CollectionEnvelope.Empty<T>() : new((IReadOnlyCollection<T>)filtered);
    }

    /// <summary>
    /// Implicitly converts a <typeparamref name="T"/> array to a <see cref="CollectionEnvelope{T}"/>.
    /// A <see langword="null"/> array becomes an empty envelope.
    /// </summary>
    public static implicit operator CollectionEnvelope<T>(T[]? operand) =>
        operand is null ? CollectionEnvelope.Empty<T>() : new((IReadOnlyCollection<T>)operand);

    /// <summary>
    /// Implicitly converts a <see cref="HashSet{T}"/> to a <see cref="CollectionEnvelope{T}"/>.
    /// A <see langword="null"/> set becomes an empty envelope.
    /// </summary>
    public static implicit operator CollectionEnvelope<T>(HashSet<T>? operand) =>
        operand is null ? CollectionEnvelope.Empty<T>() : new((IReadOnlyCollection<T>)operand);

    /// <summary>
    /// Implicitly converts a <see cref="List{T}"/> to a <see cref="CollectionEnvelope{T}"/>.
    /// A <see langword="null"/> list becomes an empty envelope.
    /// </summary>
    public static implicit operator CollectionEnvelope<T>(List<T>? operand) =>
        operand is null ? CollectionEnvelope.Empty<T>() : new((IReadOnlyCollection<T>)operand);
}

/// <summary>Non-generic factory helpers for <see cref="CollectionEnvelope{T}"/>.</summary>
[PublicAPI]
public static class CollectionEnvelope
{
    /// <summary>Returns a shared empty <see cref="CollectionEnvelope{T}"/>.</summary>
    /// <typeparam name="T">The element type of the collection.</typeparam>
    public static CollectionEnvelope<T> Empty<T>() => EmptyHolder<T>.Instance;

    /// <summary>
    /// Wraps an <see cref="IReadOnlyCollection{T}"/> without copying; a <see langword="null"/> collection produces an
    /// empty envelope.
    /// </summary>
    public static CollectionEnvelope<T> From<T>(IReadOnlyCollection<T>? operand)
    {
        return operand is null ? Empty<T>() : new(operand);
    }

    /// <summary>Wraps a <typeparamref name="T"/> array; a <see langword="null"/> array produces an empty envelope.</summary>
    public static CollectionEnvelope<T> FromArray<T>(T[]? operand)
    {
        return operand;
    }

    /// <summary>Wraps a <see cref="HashSet{T}"/>; a <see langword="null"/> set produces an empty envelope.</summary>
    public static CollectionEnvelope<T> FromHashSet<T>(HashSet<T>? operand)
    {
        return operand;
    }

    /// <summary>Wraps a <see cref="List{T}"/>; a <see langword="null"/> list produces an empty envelope.</summary>
    public static CollectionEnvelope<T> FromList<T>(List<T>? operand)
    {
        return operand;
    }

    /// <summary>
    /// Materializes <paramref name="operand"/> to an array and wraps it.
    /// A <see langword="null"/> enumerable produces an empty envelope.
    /// Enumerates <paramref name="operand"/> exactly once.
    /// </summary>
    public static CollectionEnvelope<T> FromEnumerable<T>(IEnumerable<T>? operand)
    {
        return operand is null ? Empty<T>() : new(operand.ToArray());
    }

    private static class EmptyHolder<T>
    {
        internal static readonly CollectionEnvelope<T> Instance = new([]);
    }
}
