// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Linq.Expressions;
using System.Reflection;
using Headless.Checks;
using Microsoft.EntityFrameworkCore.Query;

namespace Headless.EntityFramework.Internal;

internal static class RowLockQueryable
{
    /// <summary>
    /// Adds a call to <paramref name="operatorMethod" /> to the query. The call stays in the expression tree, so EF Core
    /// refuses to translate the query unless a provider package rewrites it: a lock is never silently dropped.
    /// </summary>
    public static IQueryable<T> Apply<T>(IQueryable<T> source, MethodInfo operatorMethod, RowLockWait wait)
        where T : class
    {
        Argument.IsNotNull(source);
        Argument.IsInEnum(wait);

        if (source.Provider is not IAsyncQueryProvider)
        {
            throw new InvalidOperationException(
                $"{operatorMethod.Name} needs an Entity Framework Core query. The source is a {source.Provider.GetType().Name}, which cannot lock database rows."
            );
        }

        return source.Provider.CreateQuery<T>(
            Expression.Call(operatorMethod, source.Expression, Expression.Constant(wait))
        );
    }
}
