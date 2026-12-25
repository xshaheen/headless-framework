// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Tests;

/// <summary>
/// Fails the first command that carries the marker after <see cref="Arm" /> with the fault a driver raises for a
/// command that ran past its timeout, lets the rest through, and counts them all. A caller that repeats the command
/// therefore succeeds and counts two.
/// </summary>
/// <remarks>
/// To use this class, link it:
/// <c>&lt;Compile Include="..\CommandTimeoutInterceptor.cs" Link="CommandTimeoutInterceptor.cs" /&gt;</c>.
/// </remarks>
internal sealed class CommandTimeoutInterceptor(Func<TimeoutException, Exception> driverFault, string marker = "")
    : DbCommandInterceptor
{
    private int _armed;
    private int _commands;

    /// <summary>The commands that carried the marker since <see cref="Arm" />.</summary>
    public int Commands => Volatile.Read(ref _commands);

    public void Arm()
    {
        Volatile.Write(ref _commands, 0);
        Volatile.Write(ref _armed, 1);
    }

    public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
        DbCommand command,
        CommandEventData eventData,
        InterceptionResult<DbDataReader> result,
        CancellationToken cancellationToken = default
    )
    {
        _FailFirst(command);

        return ValueTask.FromResult(result);
    }

    public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
        DbCommand command,
        CommandEventData eventData,
        InterceptionResult<int> result,
        CancellationToken cancellationToken = default
    )
    {
        _FailFirst(command);

        return ValueTask.FromResult(result);
    }

    private void _FailFirst(DbCommand command)
    {
        if (
            Volatile.Read(ref _armed) == 1
            && command.CommandText.Contains(marker, StringComparison.OrdinalIgnoreCase)
            && Interlocked.Increment(ref _commands) == 1
        )
        {
            throw driverFault(new TimeoutException("Timeout during reading attempt"));
        }
    }
}
