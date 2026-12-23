// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore.Query.SqlExpressions;

namespace Headless.EntityFramework.Internal;

/// <summary>The table a row-lock query locks, and the SELECT that reads it.</summary>
internal sealed record RowLockTarget(RowLockRequest Request, SelectExpression Select, TableExpression Table)
{
    /// <summary>
    /// Finds the lock target of a top-level query. EF Core pushes the queried table into a subquery for shapes such as
    /// <c>Take</c> followed by a collection include, so the walk follows the first FROM entry down to the table.
    /// </summary>
    public static RowLockTarget? Find(Expression queryExpression)
    {
        if (queryExpression is not SelectExpression select || RowLockRequest.Find(select.Tags) is not { } request)
        {
            return null;
        }

        while (select is { IsDistinct: false, GroupBy.Count: 0, Tables: [var first, ..] })
        {
            switch (first)
            {
                case TableExpression table:
                    return new(request, select, table);
                case SelectExpression subquery:
                    select = subquery;
                    continue;
            }

            break;
        }

        throw new InvalidOperationException(
            "The row lock cannot be applied, because the SQL for this query does not read the locked table directly."
        );
    }
}
