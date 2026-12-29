// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.UnitOfWork.Internal;

/// <summary>
/// Tells a fault that shows a block or a consumer cannot be repeated from one that would have hit any pass. Blocks and
/// consumers share it, so the log blames both for the same faults.
/// </summary>
internal static class RehearsalFaults
{
    /// <summary>The number SqlClient gives a command that ran past its timeout. The server never reports it.</summary>
    private const int _SqlClientTimeoutNumber = -2;

    /// <summary>
    /// Whether <paramref name="exception" /> can come from the code that ran. A cancellation, a transient database fault,
    /// and a timeout of any kind (a command, an HTTP call, a lock) say nothing about whether that code can be repeated.
    /// </summary>
    public static bool BlamesTheRepeat(Exception exception, CancellationToken cancellationToken)
    {
        return !cancellationToken.IsCancellationRequested
            && !_IsCancellationOrTimeout(exception)
            && !RelationalTransientFaults.IsTransient(exception, cancellationToken);
    }

    private static bool _IsCancellationOrTimeout(Exception exception)
    {
        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            if (current is OperationCanceledException or TimeoutException)
            {
                return true;
            }
        }

        return RelationalFaults.FindDatabaseException(exception) is { } databaseException
            && RelationalFaults.GetSqlServerErrorNumbers(databaseException).Contains(_SqlClientTimeoutNumber);
    }
}
