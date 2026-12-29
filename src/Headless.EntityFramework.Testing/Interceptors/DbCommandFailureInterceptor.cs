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
/// <param name="faultPoint">
/// Whether to throw before the command reaches the database or after the database executed it. Defaults to
/// <see cref="DbFaultPoint.BeforeExecution"/>. After execution, a matching reader is disposed before the exception is
/// thrown so the connection is free for the rollback that follows.
/// </param>
/// <param name="armed">
/// Whether the interceptor starts armed. Pass <see langword="false"/> to attach the interceptor during shared-host
/// setup and call <see cref="Arm"/> right before the command under test. Defaults to <see langword="true"/>.
/// </param>
/// <exception cref="ArgumentNullException"><paramref name="exceptionFactory"/> is <see langword="null"/>.</exception>
/// <exception cref="ArgumentOutOfRangeException">
/// <paramref name="kinds"/> is <see cref="DbCommandKinds.None"/> or contains unknown flags,
/// <paramref name="maxFailures"/> is less than 1, or <paramref name="skipMatches"/> is negative.
/// </exception>
public sealed class DbCommandFailureInterceptor(
    Func<DbCommand, Exception> exceptionFactory,
    Func<DbCommand, bool>? match = null,
    DbCommandKinds kinds = DbCommandKinds.NonQuery,
    int maxFailures = 1,
    int skipMatches = 0,
    DbFaultPoint faultPoint = DbFaultPoint.BeforeExecution,
    bool armed = true
) : DbCommandInterceptor
{
    private readonly Func<DbCommand, Exception> _exceptionFactory = Argument.IsNotNull(exceptionFactory);
    private readonly Func<DbCommand, bool>? _match = match;
    private readonly DbCommandKinds _kinds = DbCommandKindsGuard.EnsureAny(kinds);
    private readonly int _maxFailures = Argument.IsPositive(maxFailures);
    private readonly int _skipMatches = Argument.IsPositiveOrZero(skipMatches);
    private readonly DbFaultPoint _faultPoint = Argument.IsInEnum(faultPoint);
    private int _armed = armed ? 1 : 0;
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

    /// <summary>Gets whether the interceptor is currently armed to match and fail commands.</summary>
    public bool IsArmed => Volatile.Read(ref _armed) != 0;

    /// <summary>Gets how many armed matching commands have been observed since creation or the last <see cref="Reset"/>.</summary>
    public int MatchedCount => Volatile.Read(ref _matchedCount);

    /// <summary>Gets how many matching commands have been failed since creation or the last <see cref="Reset"/>.</summary>
    public int FailureCount => Volatile.Read(ref _failureCount);

    /// <summary>Gets whether at least one matching command has been failed.</summary>
    public bool Fired => FailureCount > 0;

    /// <summary>Arms the interceptor so subsequent matching commands are counted and failed.</summary>
    public void Arm() => Volatile.Write(ref _armed, 1);

    /// <summary>Disarms the interceptor so subsequent commands pass through without affecting counts.</summary>
    public void Disarm() => Volatile.Write(ref _armed, 0);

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
        _ThrowIfChosen(command, DbCommandKinds.Reader, DbFaultPoint.BeforeExecution);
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
        _ThrowIfChosen(command, DbCommandKinds.Reader, DbFaultPoint.BeforeExecution);
        return ValueTask.FromResult(result);
    }

    /// <inheritdoc />
    public override InterceptionResult<int> NonQueryExecuting(
        DbCommand command,
        CommandEventData eventData,
        InterceptionResult<int> result
    )
    {
        _ThrowIfChosen(command, DbCommandKinds.NonQuery, DbFaultPoint.BeforeExecution);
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
        _ThrowIfChosen(command, DbCommandKinds.NonQuery, DbFaultPoint.BeforeExecution);
        return ValueTask.FromResult(result);
    }

    /// <inheritdoc />
    public override InterceptionResult<object> ScalarExecuting(
        DbCommand command,
        CommandEventData eventData,
        InterceptionResult<object> result
    )
    {
        _ThrowIfChosen(command, DbCommandKinds.Scalar, DbFaultPoint.BeforeExecution);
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
        _ThrowIfChosen(command, DbCommandKinds.Scalar, DbFaultPoint.BeforeExecution);
        return ValueTask.FromResult(result);
    }

    /// <inheritdoc />
    public override DbDataReader ReaderExecuted(
        DbCommand command,
        CommandExecutedEventData eventData,
        DbDataReader result
    )
    {
        var fault = _NextFault(command, DbCommandKinds.Reader, DbFaultPoint.AfterExecution);

        if (fault is not null)
        {
            // An open reader keeps the connection busy, which would make the caller's rollback fail instead.
            result.Dispose();
            throw fault;
        }

        return result;
    }

    /// <inheritdoc />
    public override async ValueTask<DbDataReader> ReaderExecutedAsync(
        DbCommand command,
        CommandExecutedEventData eventData,
        DbDataReader result,
        CancellationToken cancellationToken = default
    )
    {
        var fault = _NextFault(command, DbCommandKinds.Reader, DbFaultPoint.AfterExecution);

        if (fault is not null)
        {
            // An open reader keeps the connection busy, which would make the caller's rollback fail instead.
            await result.DisposeAsync().ConfigureAwait(false);
            throw fault;
        }

        return result;
    }

    /// <inheritdoc />
    public override int NonQueryExecuted(DbCommand command, CommandExecutedEventData eventData, int result)
    {
        _ThrowIfChosen(command, DbCommandKinds.NonQuery, DbFaultPoint.AfterExecution);
        return result;
    }

    /// <inheritdoc />
    public override ValueTask<int> NonQueryExecutedAsync(
        DbCommand command,
        CommandExecutedEventData eventData,
        int result,
        CancellationToken cancellationToken = default
    )
    {
        _ThrowIfChosen(command, DbCommandKinds.NonQuery, DbFaultPoint.AfterExecution);
        return ValueTask.FromResult(result);
    }

    /// <inheritdoc />
    public override object? ScalarExecuted(DbCommand command, CommandExecutedEventData eventData, object? result)
    {
        _ThrowIfChosen(command, DbCommandKinds.Scalar, DbFaultPoint.AfterExecution);
        return result;
    }

    /// <inheritdoc />
    public override ValueTask<object?> ScalarExecutedAsync(
        DbCommand command,
        CommandExecutedEventData eventData,
        object? result,
        CancellationToken cancellationToken = default
    )
    {
        _ThrowIfChosen(command, DbCommandKinds.Scalar, DbFaultPoint.AfterExecution);
        return ValueTask.FromResult(result);
    }

    private void _ThrowIfChosen(DbCommand command, DbCommandKinds kind, DbFaultPoint point)
    {
        var fault = _NextFault(command, kind, point);

        if (fault is not null)
        {
            throw fault;
        }
    }

    private Exception? _NextFault(DbCommand command, DbCommandKinds kind, DbFaultPoint point)
    {
        if (
            Volatile.Read(ref _armed) == 0
            || point != _faultPoint
            || (_kinds & kind) == DbCommandKinds.None
            || (_match is not null && !_match(command))
        )
        {
            return null;
        }

        var matchNumber = Interlocked.Increment(ref _matchedCount);

        if (matchNumber <= _skipMatches)
        {
            return null;
        }

        return _TryClaimFailureSlot() ? _exceptionFactory(command) : null;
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
