// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;
using Headless.Checks;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Headless.EntityFramework.Testing;

/// <summary>
/// Fails matching EF Core commands with a caller-supplied exception (optionally skipping the first
/// <paramref name="skipMatches"/> matches), so tests can prove retry strategies, rollback atomicity, and failure paths
/// against deterministic faults without dropping real database connections.
/// </summary>
/// <param name="exceptionFactory">Creates the exception to throw for each failed command.</param>
/// <param name="match">
/// Optional predicate selecting commands to fail. When <see langword="null"/>, every command of
/// <paramref name="kinds"/> matches.
/// </param>
/// <param name="kinds">Command kinds to intercept. Defaults to <see cref="DbCommandKinds.NonQuery"/>.</param>
/// <param name="maxFailures">Maximum number of matching commands to fail. Must be at least 1. Defaults to 1.</param>
/// <param name="skipMatches">
/// Number of matching commands to let succeed before failing. Must be at least 0. Defaults to 0.
/// </param>
/// <exception cref="ArgumentNullException"><paramref name="exceptionFactory"/> is <see langword="null"/>.</exception>
/// <exception cref="ArgumentOutOfRangeException">
/// <paramref name="maxFailures"/> is less than 1 or <paramref name="skipMatches"/> is negative.
/// </exception>
[PublicAPI]
public sealed class DbCommandFailureInterceptor(
    Func<DbCommand, Exception> exceptionFactory,
    Func<DbCommand, bool>? match = null,
    DbCommandKinds kinds = DbCommandKinds.NonQuery,
    int maxFailures = 1,
    int skipMatches = 0
) : DbCommandInterceptor
{
    private readonly Func<DbCommand, Exception> _exceptionFactory = Argument.IsNotNull(exceptionFactory);
    private readonly Func<DbCommand, bool>? _match = match;
    private readonly DbCommandKinds _kinds = kinds;
    private readonly int _maxFailures = Argument.IsPositive(maxFailures);
    private readonly int _skipMatches = Argument.IsPositiveOrZero(skipMatches);
    private int _matchedCount;
    private int _failureCount;

    /// <summary>
    /// Creates an interceptor that fails the first non-query command whose <see cref="DbCommand.CommandText"/> contains
    /// every substring in <paramref name="markers"/> (ordinal).
    /// </summary>
    /// <param name="exceptionFactory">Creates the exception to throw.</param>
    /// <param name="markers">Required SQL substrings. When empty, the first non-query command fails.</param>
    public DbCommandFailureInterceptor(Func<Exception> exceptionFactory, params string[] markers)
        : this(
            _ => Argument.IsNotNull(exceptionFactory)(),
            _CreateMarkerPredicate(markers),
            DbCommandKinds.NonQuery,
            maxFailures: 1,
            skipMatches: 0
        )
    {
        Argument.IsNotNull(exceptionFactory);
    }

    /// <summary>Gets how many matching commands have been observed since creation or the last <see cref="Reset"/>.</summary>
    public int MatchedCount => Volatile.Read(ref _matchedCount);

    /// <summary>Gets how many matching commands have been failed since creation or the last <see cref="Reset"/>.</summary>
    public int FailureCount => Volatile.Read(ref _failureCount);

    /// <summary>Gets whether at least one matching command has been failed.</summary>
    public bool Fired => FailureCount > 0;

    /// <summary>Resets <see cref="MatchedCount"/> and <see cref="FailureCount"/> to zero so the interceptor can fail again.</summary>
    public void Reset()
    {
        Volatile.Write(ref _matchedCount, 0);
        Volatile.Write(ref _failureCount, 0);
    }

    /// <inheritdoc />
    public override InterceptionResult<DbDataReader> ReaderExecuting(
        DbCommand command,
        CommandEventData eventData,
        InterceptionResult<DbDataReader> result
    )
    {
        _MaybeThrow(command, DbCommandKinds.Reader);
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
        _MaybeThrow(command, DbCommandKinds.Reader);
        return ValueTask.FromResult(result);
    }

    /// <inheritdoc />
    public override InterceptionResult<int> NonQueryExecuting(
        DbCommand command,
        CommandEventData eventData,
        InterceptionResult<int> result
    )
    {
        _MaybeThrow(command, DbCommandKinds.NonQuery);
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
        _MaybeThrow(command, DbCommandKinds.NonQuery);
        return ValueTask.FromResult(result);
    }

    /// <inheritdoc />
    public override InterceptionResult<object> ScalarExecuting(
        DbCommand command,
        CommandEventData eventData,
        InterceptionResult<object> result
    )
    {
        _MaybeThrow(command, DbCommandKinds.Scalar);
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
        _MaybeThrow(command, DbCommandKinds.Scalar);
        return ValueTask.FromResult(result);
    }

    private void _MaybeThrow(DbCommand command, DbCommandKinds kind)
    {
        if ((_kinds & kind) == DbCommandKinds.None || (_match is not null && !_match(command)))
        {
            return;
        }

        var matchNumber = Interlocked.Increment(ref _matchedCount);

        if (matchNumber <= _skipMatches)
        {
            return;
        }

        if (_TryClaimFailureSlot())
        {
            throw _exceptionFactory(command);
        }
    }

    private bool _TryClaimFailureSlot()
    {
        while (true)
        {
            var current = Volatile.Read(ref _failureCount);

            if (current >= _maxFailures)
            {
                return false;
            }

            if (Interlocked.CompareExchange(ref _failureCount, current + 1, current) == current)
            {
                return true;
            }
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
