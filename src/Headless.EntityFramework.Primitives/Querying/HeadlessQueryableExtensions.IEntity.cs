// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless;
using Headless.Checks;
using Headless.Domain;
using Headless.Primitives;

namespace Microsoft.EntityFrameworkCore;

public static partial class HeadlessQueryableExtensions
{
    /// <summary>
    /// Returns the first entity with the specified <paramref name="id"/>, or throws
    /// <paramref name="orError"/> when no match is found.
    /// </summary>
    /// <typeparam name="TEntity">The entity type implementing <c>IEntity&lt;TKey&gt;</c>.</typeparam>
    /// <typeparam name="TKey">The non-null, equatable key type.</typeparam>
    /// <param name="source">The source queryable.</param>
    /// <param name="id">The primary key value to look up.</param>
    /// <param name="orError">
    /// The error to throw, such as <c>OrderErrors.NotFound()</c>. The response shows its code and message, so neither
    /// names the key.
    /// </param>
    /// <param name="cancellationToken">A token to observe while waiting for the task to complete.</param>
    /// <returns>The matching entity.</returns>
    /// <exception cref="Headless.Primitives.NotFoundException">No entity with the given key exists.</exception>
    public static async ValueTask<TEntity> FirstByIdAsync<TEntity, TKey>(
        this IQueryable<TEntity> source,
        TKey id,
        NotFoundError orError,
        CancellationToken cancellationToken = default
    )
        where TEntity : class, IEntity<TKey>
        where TKey : IEquatable<TKey> // The 'notnull' constraint is redundant because type parameter 'TId' is constrained by non-nullable type 'IEquatable<TId>'
    {
        Argument.IsNotNull(orError);

        var entity = await source.FirstOrDefaultAsync(x => x.Id.Equals(id), cancellationToken).ConfigureAwait(false);

        return entity ?? throw orError;
    }

    /// <summary>
    /// Returns the first entity with the specified <see cref="Guid"/> <paramref name="id"/>, or throws
    /// <paramref name="orError"/> when no match is found.
    /// </summary>
    /// <exception cref="Headless.Primitives.NotFoundException">No entity with the given key exists.</exception>
    public static async ValueTask<TEntity> FirstByIdAsync<TEntity>(
        this IQueryable<TEntity> source,
        Guid id,
        NotFoundError orError,
        CancellationToken cancellationToken = default
    )
        where TEntity : class, IEntity<Guid>
    {
        Argument.IsNotNull(orError);

        var entity = await source.FirstOrDefaultAsync(x => x.Id == id, cancellationToken).ConfigureAwait(false);

        return entity ?? throw orError;
    }

    /// <summary>
    /// Returns the first entity with the specified <see cref="int"/> <paramref name="id"/>, or throws
    /// <paramref name="orError"/> when no match is found.
    /// </summary>
    /// <exception cref="Headless.Primitives.NotFoundException">No entity with the given key exists.</exception>
    public static async ValueTask<TEntity> FirstByIdAsync<TEntity>(
        this IQueryable<TEntity> source,
        int id,
        NotFoundError orError,
        CancellationToken cancellationToken = default
    )
        where TEntity : class, IEntity<int>
    {
        Argument.IsNotNull(orError);

        var entity = await source.FirstOrDefaultAsync(x => x.Id == id, cancellationToken).ConfigureAwait(false);

        return entity ?? throw orError;
    }

    /// <summary>
    /// Returns the first entity with the specified <see cref="long"/> <paramref name="id"/>, or throws
    /// <paramref name="orError"/> when no match is found.
    /// </summary>
    /// <exception cref="Headless.Primitives.NotFoundException">No entity with the given key exists.</exception>
    public static async ValueTask<TEntity> FirstByIdAsync<TEntity>(
        this IQueryable<TEntity> source,
        long id,
        NotFoundError orError,
        CancellationToken cancellationToken = default
    )
        where TEntity : class, IEntity<long>
    {
        Argument.IsNotNull(orError);

        var entity = await source.FirstOrDefaultAsync(x => x.Id == id, cancellationToken).ConfigureAwait(false);

        return entity ?? throw orError;
    }

    /// <summary>
    /// Returns the first entity with the specified <see cref="string"/> <paramref name="id"/>, or throws
    /// <paramref name="orError"/> when no match is found.
    /// </summary>
    /// <exception cref="Headless.Primitives.NotFoundException">No entity with the given key exists.</exception>
    public static async ValueTask<TEntity> FirstByIdAsync<TEntity>(
        this IQueryable<TEntity> source,
        string id,
        NotFoundError orError,
        CancellationToken cancellationToken = default
    )
        where TEntity : class, IEntity<string>
    {
        Argument.IsNotNull(orError);

        var entity = await source.FirstOrDefaultAsync(x => x.Id == id, cancellationToken).ConfigureAwait(false);

        return entity ?? throw orError;
    }
}
