// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Query;

namespace Headless.EntityFramework.Internal;

internal static class RowLockOptions
{
    /// <summary>
    /// Enables row locks on a context. <paramref name="queryInterceptor" /> must be one shared instance per provider,
    /// because EF Core builds a new internal service provider for every distinct singleton interceptor.
    /// </summary>
    public static void Enable<TGeneratorFactory>(
        DbContextOptionsBuilder builder,
        RowLockQueryInterceptor queryInterceptor
    )
        where TGeneratorFactory : class, IQuerySqlGeneratorFactory
    {
        builder.ReplaceService<IQuerySqlGeneratorFactory, TGeneratorFactory>();

        var existing = builder.Options.FindExtension<CoreOptionsExtension>()?.Interceptors;

        if (existing?.Contains(RowLockTransactionInterceptor.Instance) != true)
        {
            builder.AddInterceptors(queryInterceptor, RowLockTransactionInterceptor.Instance);
        }
    }
}
