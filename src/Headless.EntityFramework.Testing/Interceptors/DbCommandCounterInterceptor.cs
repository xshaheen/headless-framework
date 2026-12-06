// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;
using Headless.Checks;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Headless.EntityFramework.Testing;

/// <summary>
/// Counts EF Core database commands executed through a context, both total (<see cref="All"/>) and those matching a
/// filter (<see cref="Matching"/>), so tests can assert query-count budgets and guard against N+1 regressions.
/// </summary>
/// <param name="match">
/// Optional predicate selecting commands counted in <see cref="Matching"/>. When <see langword="null"/>, every
/// command of <paramref name="matchKinds"/> matches.
/// </param>
/// <param name="matchKinds">Command kinds eligible for <see cref="Matching"/>. Defaults to <see cref="DbCommandKinds.Reads"/>.</param>
[PublicAPI]
public sealed class DbCommandCounterInterceptor(
    Func<DbCommand, bool>? match = null,
    DbCommandKinds matchKinds = DbCommandKinds.Reads
) : DbCommandInterceptor
{
    private readonly Func<DbCommand, bool>? _match = match;
    private readonly DbCommandKinds _matchKinds = matchKinds;
    private int _all;
    private int _matching;

    /// <summary>
    /// Creates a counter whose <see cref="Matching"/> count tracks read commands (<see cref="DbCommandKinds.Reads"/>)
    /// whose <see cref="DbCommand.CommandText"/> contains every substring in <paramref name="markers"/> (ordinal).
    /// </summary>
    /// <param name="markers">Required SQL substrings. When empty, every read command matches.</param>
    public DbCommandCounterInterceptor(params string[] markers)
        : this(_CreateMarkerPredicate(markers), DbCommandKinds.Reads) { }

    /// <summary>Gets the total number of commands executed since creation or the last <see cref="Reset"/>.</summary>
    public int All => Volatile.Read(ref _all);

    /// <summary>Gets the number of matching commands executed since creation or the last <see cref="Reset"/>.</summary>
    public int Matching => Volatile.Read(ref _matching);

    /// <summary>Resets <see cref="All"/> and <see cref="Matching"/> to zero.</summary>
    public void Reset()
    {
        Volatile.Write(ref _all, 0);
        Volatile.Write(ref _matching, 0);
    }

    /// <inheritdoc />
    public override InterceptionResult<DbDataReader> ReaderExecuting(
        DbCommand command,
        CommandEventData eventData,
        InterceptionResult<DbDataReader> result
    )
    {
        _Count(command, DbCommandKinds.Reader);
        return result;
    }

    /// <inheritdoc />
    public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
        DbCommand command,
        CommandEventData eventData,
        InterceptionResult<DbDataReader> result,
        CancellationToken cancellationToken = default
    )
    {
        _Count(command, DbCommandKinds.Reader);
        return ValueTask.FromResult(result);
    }

    /// <inheritdoc />
    public override InterceptionResult<int> NonQueryExecuting(
        DbCommand command,
        CommandEventData eventData,
        InterceptionResult<int> result
    )
    {
        _Count(command, DbCommandKinds.NonQuery);
        return result;
    }

    /// <inheritdoc />
    public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
        DbCommand command,
        CommandEventData eventData,
        InterceptionResult<int> result,
        CancellationToken cancellationToken = default
    )
    {
        _Count(command, DbCommandKinds.NonQuery);
        return ValueTask.FromResult(result);
    }

    /// <inheritdoc />
    public override InterceptionResult<object> ScalarExecuting(
        DbCommand command,
        CommandEventData eventData,
        InterceptionResult<object> result
    )
    {
        _Count(command, DbCommandKinds.Scalar);
        return result;
    }

    /// <inheritdoc />
    public override ValueTask<InterceptionResult<object>> ScalarExecutingAsync(
        DbCommand command,
        CommandEventData eventData,
        InterceptionResult<object> result,
        CancellationToken cancellationToken = default
    )
    {
        _Count(command, DbCommandKinds.Scalar);
        return ValueTask.FromResult(result);
    }

    private void _Count(DbCommand command, DbCommandKinds kind)
    {
        Interlocked.Increment(ref _all);

        if ((_matchKinds & kind) != DbCommandKinds.None && (_match is null || _match(command)))
        {
            Interlocked.Increment(ref _matching);
        }
    }

    private static Func<DbCommand, bool>? _CreateMarkerPredicate(string[] markers)
    {
        Argument.IsNotNull(markers);

        if (markers.Length == 0)
        {
            return null;
        }

        string[] copy = [.. markers];

        return command =>
        {
            var sql = command.CommandText;

            foreach (var marker in copy)
            {
                if (!sql.Contains(marker, StringComparison.Ordinal))
                {
                    return false;
                }
            }

            return true;
        };
    }
}
