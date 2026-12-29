// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Sql;
using Headless.UnitOfWork.Internal;
using Microsoft.EntityFrameworkCore;

namespace Headless.Jobs.Infrastructure;

internal static class JobsCancellableStatement
{
    /// <summary>
    /// Runs one EF statement under the context's execution strategy, and reports a driver error that the caller's cancel
    /// caused as the cancellation. The shared EF runner cannot do it, because its package does not know the SQL drivers.
    /// </summary>
    public static Task<TResult> RunCancellableStatementAsync<TResult>(
        this DbContext context,
        Func<CancellationToken, Task<TResult>> statement,
        CancellationToken cancellationToken
    ) => SqlCancellation.ObserveAsync(context.RunStatementAsync(statement, cancellationToken), cancellationToken);
}
