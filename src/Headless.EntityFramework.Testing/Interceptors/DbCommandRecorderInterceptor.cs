// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using System.Data.Common;
using Headless.Checks;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Headless.EntityFramework.Testing;

/// <summary>
/// Records and counts EF Core database commands executed through a context, tracking total commands
/// (<see cref="AllCount"/>) and matching commands (<see cref="Commands"/> / <see cref="MatchingCount"/>) with their SQL
/// text and parameters, so tests can assert query-count budgets, inspect generated SQL, and guard against N+1
/// regressions.
/// </summary>
/// <param name="match">
/// Optional predicate selecting commands recorded in <see cref="Commands"/>. When <see langword="null"/>, every
/// command of <paramref name="matchKinds"/> is recorded.
/// </param>
/// <param name="matchKinds">
/// Command kinds eligible for <see cref="Commands"/>. Defaults to <see cref="DbCommandKinds.All"/>.
/// </param>
/// <exception cref="ArgumentOutOfRangeException"><paramref name="matchKinds"/> contains unknown flags.</exception>
public sealed class DbCommandRecorderInterceptor(
    Func<DbCommand, bool>? match = null,
    DbCommandKinds matchKinds = DbCommandKinds.All
) : DbCommandInterceptor
{
    private readonly Func<DbCommand, bool>? _match = match;
    private readonly DbCommandKinds _matchKinds = DbCommandKindsGuard.EnsureKnown(matchKinds);
    private readonly ConcurrentQueue<RecordedDbCommand> _commands = new();
    private int _allCount;
    private int _matchingCount;

    /// <summary>
    /// Creates a recorder whose <see cref="Commands"/> tracks read commands (<see cref="DbCommandKinds.Reads"/>) whose
    /// <see cref="DbCommand.CommandText"/> contains every substring in <paramref name="markers"/> (ordinal).
    /// </summary>
    /// <param name="markers">Required SQL substrings. When empty, every read command is recorded.</param>
    public DbCommandRecorderInterceptor(params string[] markers)
        : this(_CreateMarkerPredicate(markers), DbCommandKinds.Reads) { }

    /// <summary>Gets the recorded matching commands, oldest first. Safe to read while other threads execute queries.</summary>
    public IReadOnlyList<RecordedDbCommand> Commands => [.. _commands];

    /// <summary>Gets the SQL text of each recorded matching command, oldest first.</summary>
    public IReadOnlyList<string> Statements => [.. _commands.Select(static c => c.CommandText)];

    /// <summary>Gets the total number of commands executed since creation or the last <see cref="Clear"/>.</summary>
    public int AllCount => Volatile.Read(ref _allCount);

    /// <summary>Gets the number of matching commands recorded since creation or the last <see cref="Clear"/>.</summary>
    public int MatchingCount => Volatile.Read(ref _matchingCount);

    /// <summary>Clears all recorded commands and resets <see cref="AllCount"/> and <see cref="MatchingCount"/> to zero.</summary>
    public void Clear()
    {
        _commands.Clear();
        Volatile.Write(ref _allCount, 0);
        Volatile.Write(ref _matchingCount, 0);
    }

    /// <inheritdoc />
    public override InterceptionResult<DbDataReader> ReaderExecuting(
        DbCommand command,
        CommandEventData eventData,
        InterceptionResult<DbDataReader> result
    )
    {
        _Record(command, DbCommandKinds.Reader);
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
        _Record(command, DbCommandKinds.Reader);
        return ValueTask.FromResult(result);
    }

    /// <inheritdoc />
    public override InterceptionResult<int> NonQueryExecuting(
        DbCommand command,
        CommandEventData eventData,
        InterceptionResult<int> result
    )
    {
        _Record(command, DbCommandKinds.NonQuery);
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
        _Record(command, DbCommandKinds.NonQuery);
        return ValueTask.FromResult(result);
    }

    /// <inheritdoc />
    public override InterceptionResult<object> ScalarExecuting(
        DbCommand command,
        CommandEventData eventData,
        InterceptionResult<object> result
    )
    {
        _Record(command, DbCommandKinds.Scalar);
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
        _Record(command, DbCommandKinds.Scalar);
        return ValueTask.FromResult(result);
    }

    private void _Record(DbCommand command, DbCommandKinds kind)
    {
        Interlocked.Increment(ref _allCount);

        if ((_matchKinds & kind) == DbCommandKinds.None || (_match is not null && !_match(command)))
        {
            return;
        }

        List<KeyValuePair<string, object?>> parameters = [];

        foreach (DbParameter parameter in command.Parameters)
        {
            parameters.Add(new(parameter.ParameterName, parameter.Value is DBNull ? null : parameter.Value));
        }

        _commands.Enqueue(new RecordedDbCommand(kind, command.CommandText, parameters));
        Interlocked.Increment(ref _matchingCount);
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
