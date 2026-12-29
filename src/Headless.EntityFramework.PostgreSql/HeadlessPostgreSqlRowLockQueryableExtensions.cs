// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.EntityFramework;
using Headless.EntityFramework.Internal;
using Microsoft.EntityFrameworkCore.Query;

namespace System.Linq;

/// <summary>The row lock only PostgreSQL has. Enable it with <c>UsePostgreSqlRowLocks</c>.</summary>
public static class HeadlessPostgreSqlRowLockQueryableExtensions
{
    /// <summary>
    /// Locks the rows for a change that leaves their key alone, and waits for a transaction that already holds them. It
    /// blocks what <c>ForUpdate</c> blocks, except that other transactions can still insert rows whose foreign key
    /// references a locked row.
    /// </summary>
    /// <remarks>Prefer it over <c>ForUpdate</c> for a parent row, unless this transaction deletes the row or changes its key.</remarks>
    /// <inheritdoc cref="HeadlessRowLockQueryableExtensions.ForUpdate{T}(IQueryable{T}, RowLockWait)" path="/param|/returns|/exception|/typeparam" />
    [MustUse("assign or enumerate the returned query")]
    [RowLockOperator(RowLockStrength.NoKeyUpdate)]
    public static IQueryable<T> ForNoKeyUpdate<T>(this IQueryable<T> source)
        where T : class
    {
        return source.ForNoKeyUpdate(RowLockWait.Wait);
    }

    /// <summary>
    /// Locks the rows for a change that leaves their key alone, as <see cref="ForNoKeyUpdate{T}(IQueryable{T})" /> does.
    /// </summary>
    /// <inheritdoc cref="HeadlessRowLockQueryableExtensions.ForUpdate{T}(IQueryable{T}, RowLockWait)" path="/param|/returns|/exception|/typeparam" />
    [MustUse("assign or enumerate the returned query")]
    [RowLockOperator(RowLockStrength.NoKeyUpdate)]
    public static IQueryable<T> ForNoKeyUpdate<T>(this IQueryable<T> source, [NotParameterized] RowLockWait wait)
        where T : class
    {
        return RowLockQueryable.Apply(
            source,
            ((Func<IQueryable<T>, RowLockWait, IQueryable<T>>)ForNoKeyUpdate).Method,
            wait
        );
    }
}
