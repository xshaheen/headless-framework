// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;

namespace Headless.UnitOfWork.Internal;

/// <summary>
/// Recognizes the fault Npgsql raises for a command that ran past its timeout. Npgsql calls that fault transient, but
/// repeating the command holds the caller, and loads the database, for the whole timeout again.
/// </summary>
internal static class CommandTimeoutFaults
{
    /// <summary>
    /// Returns whether <paramref name="exception" /> is a driver fault directly around a <see cref="TimeoutException" />.
    /// </summary>
    /// <remarks>
    /// A connection that could not be opened in time, or a pool with no free connection, raises the same shape and is
    /// worth another attempt. The driver does not tell them apart, so ask only about a fault raised after the
    /// connection was open. SQL Server's command timeout has another shape and is not in the transient set.
    /// </remarks>
    public static bool IsDriverTimeout(Exception exception) =>
        RelationalFaults.FindDatabaseException(exception) is { InnerException: TimeoutException };
}
