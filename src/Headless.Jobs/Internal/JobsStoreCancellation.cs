// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;

namespace Headless.Jobs.Internal;

/// <summary>
/// Tells what a store call that was cancelled in flight left behind from any other failure. A driver can report the
/// cancel as its own error, and a caller that knows it cancelled must not report that error as a store fault.
/// </summary>
internal static class JobsStoreCancellation
{
    // PostgreSQL query_canceled: the server's acknowledgment of the driver's cancel request, not a fault of the store.
    private const string _QueryCanceledSqlState = "57014";

    /// <summary>
    /// Whether a cancel explains the whole failure. Ask it only after the token was cancelled, because a database fault
    /// raised while the token is live is a real one.
    /// </summary>
    public static bool Explains(Exception exception)
    {
        return exception switch
        {
            OperationCanceledException => true,
            // A sweep reports the steps that failed together, and one programming error among them must not go quiet.
            AggregateException { InnerExceptions.Count: > 0 } aggregate => aggregate.InnerExceptions.All(Explains),
            _ => RelationalFaults.FindDatabaseException(exception) is not null,
        };
    }

    /// <summary>
    /// Whether a cancellation carries a driver error that a failing store raises too, so a run of them may be an outage
    /// that keeps coinciding with cancels.
    /// </summary>
    public static bool MayHideStoreFault(OperationCanceledException exception)
    {
        if (RelationalFaults.FindDatabaseException(exception) is { } fault)
        {
            return !string.Equals(fault.SqlState, _QueryCanceledSqlState, StringComparison.Ordinal);
        }

        // SqlClient reports some cancels as a bare InvalidOperationException; a derived type is another failure.
        return exception.InnerException?.GetType() == typeof(InvalidOperationException);
    }
}
