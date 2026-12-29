// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;
using Headless.Checks;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Headless.EntityFramework.Testing;

/// <summary>
/// Runs an armed one-shot async callback right before or right after the next matching EF Core SQL command executes, so
/// a test can deterministically commit a competing write between two statements of a unit of work (including post-read
/// races where the caller has already read rows before the competing write lands).
/// </summary>
/// <remarks>
/// The callback runs with <see cref="ExecutionContext.SuppressFlow"/> so it never inherits or mutates the caller's
/// ambient tenant, user, or request context; open a fresh scope (with its own database connection) inside the
/// callback, especially under <see cref="DbFaultPoint.AfterExecution"/> where a reader command's
/// <see cref="DbDataReader"/> is still open on the caller's connection. The interceptor disarms atomically before
/// invoking the callback so the callback's own queries never re-trigger it.
/// </remarks>
/// <param name="match">Predicate matching the target command.</param>
/// <param name="kinds">Command kinds to observe. Defaults to <see cref="DbCommandKinds.Reads"/>.</param>
/// <param name="faultPoint">
/// Whether to run the armed callback before the command executes or right after it executes. Defaults to
/// <see cref="DbFaultPoint.BeforeExecution"/>.
/// </param>
/// <exception cref="ArgumentNullException"><paramref name="match"/> is <see langword="null"/>.</exception>
/// <exception cref="ArgumentOutOfRangeException">
/// <paramref name="kinds"/> is <see cref="DbCommandKinds.None"/> or contains unknown flags.
/// </exception>
/// <exception cref="System.ComponentModel.InvalidEnumArgumentException">
/// <paramref name="faultPoint"/> is not a defined <see cref="DbFaultPoint"/> value.
/// </exception>
public sealed class DbCommandRaceInterceptor(
    Func<DbCommand, bool> match,
    DbCommandKinds kinds = DbCommandKinds.Reads,
    DbFaultPoint faultPoint = DbFaultPoint.BeforeExecution
) : DbCommandInterceptor
{
    private readonly Func<DbCommand, bool> _match = Argument.IsNotNull(match);
    private readonly DbCommandKinds _kinds = DbCommandKindsGuard.EnsureAny(kinds);
    private readonly DbFaultPoint _faultPoint = Argument.IsInEnum(faultPoint);
    private ArmedRace? _armed;
    private int _fired;

    /// <summary>
    /// Creates an interceptor that triggers before the next read command (<see cref="DbCommandKinds.Reads"/>) whose
    /// <see cref="DbCommand.CommandText"/> contains every substring in <paramref name="markers"/> (ordinal).
    /// </summary>
    /// <param name="markers">One or more required SQL substrings.</param>
    public DbCommandRaceInterceptor(params string[] markers)
        : this(_CreateMarkerPredicate(markers), DbCommandKinds.Reads, DbFaultPoint.BeforeExecution) { }

    /// <summary>
    /// Creates an interceptor that triggers at <paramref name="faultPoint"/> for the next read command
    /// (<see cref="DbCommandKinds.Reads"/>) whose <see cref="DbCommand.CommandText"/> contains every substring in
    /// <paramref name="markers"/> (ordinal).
    /// </summary>
    /// <param name="faultPoint">Whether to fire before or after the matching command executes.</param>
    /// <param name="markers">One or more required SQL substrings.</param>
    public DbCommandRaceInterceptor(DbFaultPoint faultPoint, params string[] markers)
        : this(_CreateMarkerPredicate(markers), DbCommandKinds.Reads, faultPoint) { }

    /// <summary>Gets whether a one-shot callback is currently armed.</summary>
    public bool IsArmed => Volatile.Read(ref _armed) is not null;

    /// <summary>Gets whether the armed callback has fired since creation or the last <see cref="Reset"/>.</summary>
    public bool Fired => Volatile.Read(ref _fired) == 1;

    /// <summary>Arms a one-shot callback to run on the next matching async command.</summary>
    /// <param name="callback">The competing async work to execute when the matching command runs.</param>
    /// <exception cref="ArgumentNullException"><paramref name="callback"/> is <see langword="null"/>.</exception>
    public void Arm(Func<CancellationToken, Task> callback)
    {
        Argument.IsNotNull(callback);
        Volatile.Write(ref _fired, 0);
        Volatile.Write(ref _armed, new ArmedRace(Match: null, callback));
    }

    /// <summary>Arms a one-shot callback to run on the next matching async command.</summary>
    /// <param name="callback">The competing async work to execute when the matching command runs.</param>
    /// <exception cref="ArgumentNullException"><paramref name="callback"/> is <see langword="null"/>.</exception>
    public void Arm(Func<Task> callback)
    {
        Argument.IsNotNull(callback);
        Arm(_ => callback());
    }

    /// <summary>
    /// Arms a one-shot callback with an additional per-arm command predicate, allowing a shared-host interceptor to
    /// target different statements across tests.
    /// </summary>
    /// <param name="match">Additional predicate that must also match alongside the constructor's predicate.</param>
    /// <param name="callback">The competing async work to execute when the matching command runs.</param>
    /// <exception cref="ArgumentNullException">
    /// <paramref name="match"/> or <paramref name="callback"/> is <see langword="null"/>.
    /// </exception>
    public void Arm(Func<DbCommand, bool> match, Func<CancellationToken, Task> callback)
    {
        Argument.IsNotNull(match);
        Argument.IsNotNull(callback);
        Volatile.Write(ref _fired, 0);
        Volatile.Write(ref _armed, new ArmedRace(match, callback));
    }

    /// <summary>
    /// Arms a one-shot callback with an additional per-arm command predicate, allowing a shared-host interceptor to
    /// target different statements across tests.
    /// </summary>
    /// <param name="match">Additional predicate that must also match alongside the constructor's predicate.</param>
    /// <param name="callback">The competing async work to execute when the matching command runs.</param>
    /// <exception cref="ArgumentNullException">
    /// <paramref name="match"/> or <paramref name="callback"/> is <see langword="null"/>.
    /// </exception>
    public void Arm(Func<DbCommand, bool> match, Func<Task> callback)
    {
        Argument.IsNotNull(match);
        Argument.IsNotNull(callback);
        Arm(match, _ => callback());
    }

    /// <summary>Disarms any pending callback and resets <see cref="Fired"/> to <see langword="false"/>.</summary>
    public void Reset()
    {
        Volatile.Write(ref _armed, null);
        Volatile.Write(ref _fired, 0);
    }

    /// <inheritdoc />
    public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
        DbCommand command,
        CommandEventData eventData,
        InterceptionResult<DbDataReader> result,
        CancellationToken cancellationToken = default
    )
    {
        await _MaybeFireAsync(command, DbCommandKinds.Reader, DbFaultPoint.BeforeExecution, cancellationToken)
            .ConfigureAwait(false);
        return result;
    }

    /// <inheritdoc />
    public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
        DbCommand command,
        CommandEventData eventData,
        InterceptionResult<int> result,
        CancellationToken cancellationToken = default
    )
    {
        await _MaybeFireAsync(command, DbCommandKinds.NonQuery, DbFaultPoint.BeforeExecution, cancellationToken)
            .ConfigureAwait(false);
        return result;
    }

    /// <inheritdoc />
    public override async ValueTask<InterceptionResult<object>> ScalarExecutingAsync(
        DbCommand command,
        CommandEventData eventData,
        InterceptionResult<object> result,
        CancellationToken cancellationToken = default
    )
    {
        await _MaybeFireAsync(command, DbCommandKinds.Scalar, DbFaultPoint.BeforeExecution, cancellationToken)
            .ConfigureAwait(false);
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
        try
        {
            await _MaybeFireAsync(command, DbCommandKinds.Reader, DbFaultPoint.AfterExecution, cancellationToken)
                .ConfigureAwait(false);
        }
        catch
        {
            // Dispose the open reader if the race callback throws so the connection is not left pinned open.
            await result.DisposeAsync().ConfigureAwait(false);
            throw;
        }

        return result;
    }

    /// <inheritdoc />
    public override async ValueTask<int> NonQueryExecutedAsync(
        DbCommand command,
        CommandExecutedEventData eventData,
        int result,
        CancellationToken cancellationToken = default
    )
    {
        await _MaybeFireAsync(command, DbCommandKinds.NonQuery, DbFaultPoint.AfterExecution, cancellationToken)
            .ConfigureAwait(false);
        return result;
    }

    /// <inheritdoc />
    public override async ValueTask<object?> ScalarExecutedAsync(
        DbCommand command,
        CommandExecutedEventData eventData,
        object? result,
        CancellationToken cancellationToken = default
    )
    {
        await _MaybeFireAsync(command, DbCommandKinds.Scalar, DbFaultPoint.AfterExecution, cancellationToken)
            .ConfigureAwait(false);
        return result;
    }

    private async Task _MaybeFireAsync(
        DbCommand command,
        DbCommandKinds kind,
        DbFaultPoint point,
        CancellationToken cancellationToken
    )
    {
        if (
            point == _faultPoint
            && (_kinds & kind) != DbCommandKinds.None
            && Volatile.Read(ref _armed) is { } armed
            && _match(command)
            && (armed.Match is null || armed.Match(command))
        )
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (Interlocked.CompareExchange(ref _armed, value: null, comparand: armed) == armed)
            {
                Volatile.Write(ref _fired, 1);

                Task race;

                using (ExecutionContext.SuppressFlow())
                {
#pragma warning disable CA2016 // Already checked before disarming; once marked Fired, the callback itself must observe the token instead of Task.Run short-circuiting it.
                    race = Task.Run(() => armed.Callback(cancellationToken));
#pragma warning restore CA2016
                }

                await race.ConfigureAwait(false);
            }
        }
    }

    private sealed record ArmedRace(Func<DbCommand, bool>? Match, Func<CancellationToken, Task> Callback);

    private static Func<DbCommand, bool> _CreateMarkerPredicate(string[] markers)
    {
        Argument.IsNotNull(markers);
        Argument.IsNotEmpty(markers);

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
