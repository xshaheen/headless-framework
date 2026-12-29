// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;

namespace Headless.AuditLog;

/// <summary>
/// Reports a driver fault that the caller's cancel caused as <see cref="OperationCanceledException" />, so a cancelled
/// relational audit-log call throws the same exception on SQL Server as on PostgreSQL.
/// </summary>
internal static class RelationalAuditLogCancellation
{
    public static bool IsCancellation(Exception exception, CancellationToken cancellationToken)
    {
        Argument.IsNotNull(exception);

        return cancellationToken.IsCancellationRequested
            && exception is not OperationCanceledException
            && (
                exception.GetType() == typeof(InvalidOperationException)
                || RelationalFaults.FindDatabaseException(exception) is not null
            );
    }

    public static OperationCanceledException ToOperationCanceled(
        Exception exception,
        CancellationToken cancellationToken
    )
    {
        Argument.IsNotNull(exception);

        return new OperationCanceledException(
            "The database command was cancelled.",
            RelationalFaults.FindDatabaseException(exception) ?? exception,
            cancellationToken
        );
    }

    public static async Task<T> ObserveAsync<T>(Task<T> call, CancellationToken cancellationToken)
    {
        _ = Argument.IsNotNull(call);

        try
        {
            return await call.ConfigureAwait(false);
        }
        catch (Exception exception) when (IsCancellation(exception, cancellationToken))
        {
            throw ToOperationCanceled(exception, cancellationToken);
        }
    }

    public static async Task ObserveAsync(Task call, CancellationToken cancellationToken)
    {
        _ = Argument.IsNotNull(call);

        try
        {
            await call.ConfigureAwait(false);
        }
        catch (Exception exception) when (IsCancellation(exception, cancellationToken))
        {
            throw ToOperationCanceled(exception, cancellationToken);
        }
    }

    public static async ValueTask<T> ObserveAsync<T>(ValueTask<T> call, CancellationToken cancellationToken)
    {
        try
        {
            return await call.ConfigureAwait(false);
        }
        catch (Exception exception) when (IsCancellation(exception, cancellationToken))
        {
            throw ToOperationCanceled(exception, cancellationToken);
        }
    }
}
