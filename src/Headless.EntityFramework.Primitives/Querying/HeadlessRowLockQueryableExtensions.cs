// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.ComponentModel;
using Headless.Checks;
using Headless.EntityFramework;
using Headless.EntityFramework.Internal;
using Microsoft.EntityFrameworkCore.Query;

namespace System.Linq;

/// <summary>
/// Locks the rows an EF Core query reads until the current transaction ends. Enable them on the context with
/// <c>UsePostgreSqlRowLocks</c> (<c>Headless.EntityFramework.PostgreSql</c>) or <c>UseSqlServerRowLocks</c>
/// (<c>Headless.EntityFramework.SqlServer</c>). Without one, EF Core refuses to translate the query.
/// </summary>
/// <remarks>
/// <para>
/// Only the rows of the table the query starts from are locked. Joined and included tables, and owned types in their
/// own table, are read without a lock.
/// </para>
/// <para>
/// A tracking query returns the instance the context already tracks, with the values it had before the lock. Query with
/// <c>AsNoTracking</c>, or call <c>ReloadAsync</c> on the entry after the lock, to read the locked values.
/// </para>
/// </remarks>
public static class HeadlessRowLockQueryableExtensions
{
    /// <summary>
    /// Locks the rows for a change, and waits for a transaction that already holds them. No other transaction can
    /// update, delete, or lock them with <c>ForUpdate</c> until this one ends.
    /// </summary>
    /// <remarks>
    /// On PostgreSQL the lock also blocks <c>ForShare</c>. On SQL Server it is an update lock, which admits shared
    /// readers, so a <c>ForShare</c> query succeeds beside it.
    /// </remarks>
    /// <inheritdoc cref="ForUpdate{T}(IQueryable{T}, RowLockWait)" path="/param|/returns|/exception|/typeparam" />
    [MustUse("assign or enumerate the returned query")]
    [RowLockOperator(RowLockStrength.Update)]
    public static IQueryable<T> ForUpdate<T>(this IQueryable<T> source)
        where T : class
    {
        return source.ForUpdate(RowLockWait.Wait);
    }

    /// <summary>Locks the rows for a change, as <see cref="ForUpdate{T}(IQueryable{T})" /> does.</summary>
    /// <typeparam name="T">The entity whose rows are locked.</typeparam>
    /// <param name="source">A query over one mapped table. Filter, order, and page before or after the lock.</param>
    /// <param name="wait">What to do about a row another transaction holds.</param>
    /// <returns>The query, which locks its rows when it runs.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="source" /> is <see langword="null" />.</exception>
    /// <exception cref="InvalidEnumArgumentException"><paramref name="wait" /> is not a defined value.</exception>
    /// <exception cref="InvalidOperationException">
    /// <paramref name="source" /> is not an EF Core query. Running the query also throws it when the context has no
    /// transaction, row locks are not enabled for its engine, or the query's shape cannot be locked: a set operation,
    /// <c>Distinct</c>, <c>GroupBy</c>, an aggregate, a split query, raw SQL, a view, or an entity stored in several
    /// tables.
    /// </exception>
    [MustUse("assign or enumerate the returned query")]
    [RowLockOperator(RowLockStrength.Update)]
    public static IQueryable<T> ForUpdate<T>(this IQueryable<T> source, [NotParameterized] RowLockWait wait)
        where T : class
    {
        return RowLockQueryable.Apply(
            source,
            ((Func<IQueryable<T>, RowLockWait, IQueryable<T>>)ForUpdate).Method,
            wait
        );
    }

    /// <summary>
    /// Locks the rows against change, and waits for a transaction that is changing them. Other transactions can take
    /// the same shared lock, but none can update or delete the rows until every holder ends.
    /// </summary>
    /// <remarks>
    /// Two transactions that share a lock and then both update the row deadlock. Use <c>ForUpdate</c> when this
    /// transaction will change the row.
    /// </remarks>
    /// <inheritdoc cref="ForUpdate{T}(IQueryable{T}, RowLockWait)" path="/param|/returns|/exception|/typeparam" />
    [MustUse("assign or enumerate the returned query")]
    [RowLockOperator(RowLockStrength.Share)]
    public static IQueryable<T> ForShare<T>(this IQueryable<T> source)
        where T : class
    {
        return source.ForShare(RowLockWait.Wait);
    }

    /// <summary>Locks the rows against change, as <see cref="ForShare{T}(IQueryable{T})" /> does.</summary>
    /// <inheritdoc cref="ForUpdate{T}(IQueryable{T}, RowLockWait)" path="/param|/returns|/exception|/typeparam" />
    [MustUse("assign or enumerate the returned query")]
    [RowLockOperator(RowLockStrength.Share)]
    public static IQueryable<T> ForShare<T>(this IQueryable<T> source, [NotParameterized] RowLockWait wait)
        where T : class
    {
        return RowLockQueryable.Apply(source, ((Func<IQueryable<T>, RowLockWait, IQueryable<T>>)ForShare).Method, wait);
    }
}
