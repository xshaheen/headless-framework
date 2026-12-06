// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;
using Headless.Checks;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Headless.EntityFramework.Testing;

/// <summary>
/// Runs an armed one-shot async callback right before the next matching EF Core SQL command executes, so a test can
/// deterministically commit a competing write between two statements of a unit of work.
/// </summary>
/// <remarks>
/// The callback runs with <see cref="ExecutionContext.SuppressFlow"/> so it never inherits or mutates the caller's
/// ambient tenant, user, or request context; open a fresh scope inside the callback. The interceptor disarms
/// atomically before invoking the callback so the callback's own queries never re-trigger it.
/// </remarks>
/// <param name="match">Predicate matching the target command.</param>
/// <param name="kinds">Command kinds to observe. Defaults to <see cref="DbCommandKinds.Reads"/>.</param>
[PublicAPI]
public sealed class DbCommandRaceInterceptor(Func<DbCommand, bool> match, DbCommandKinds kinds = DbCommandKinds.Reads)
    : DbCommandInterceptor
{
    private readonly Func<DbCommand, bool> _match = Argument.IsNotNull(match);
    private readonly DbCommandKinds _kinds = kinds;
    private Func<CancellationToken, Task>? _beforeNextCommand;
    private int _fired;

    /// <summary>
    /// Creates an interceptor that triggers before the next read command (<see cref="DbCommandKinds.Reads"/>) whose
    /// <see cref="DbCommand.CommandText"/> contains every substring in <paramref name="markers"/> (ordinal).
    /// </summary>
    /// <param name="markers">One or more required SQL substrings.</param>
    public DbCommandRaceInterceptor(params string[] markers)
        : this(_CreateMarkerPredicate(markers), DbCommandKinds.Reads) { }

    /// <summary>Gets whether the armed callback has fired since creation or the last <see cref="Reset"/>.</summary>
    public bool Fired => Volatile.Read(ref _fired) == 1;

    /// <summary>Arms a one-shot callback to run before the next matching async command.</summary>
    /// <param name="callback">The competing async work to execute before the command runs.</param>
    public void Arm(Func<CancellationToken, Task> callback)
    {
        Argument.IsNotNull(callback);
        Volatile.Write(ref _fired, 0);
        Volatile.Write(ref _beforeNextCommand, callback);
    }

    /// <summary>Arms a one-shot callback to run before the next matching async command.</summary>
    /// <param name="callback">The competing async work to execute before the command runs.</param>
    public void Arm(Func<Task> callback)
    {
        Argument.IsNotNull(callback);
        Arm(_ => callback());
    }

    /// <summary>Disarms any pending callback and resets <see cref="Fired"/> to <see langword="false"/>.</summary>
    public void Reset()
    {
        Volatile.Write(ref _beforeNextCommand, null);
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
        await _MaybeFireAsync(command, DbCommandKinds.Reader, cancellationToken).ConfigureAwait(false);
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
        await _MaybeFireAsync(command, DbCommandKinds.NonQuery, cancellationToken).ConfigureAwait(false);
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
        await _MaybeFireAsync(command, DbCommandKinds.Scalar, cancellationToken).ConfigureAwait(false);
        return result;
    }

    private async Task _MaybeFireAsync(DbCommand command, DbCommandKinds kind, CancellationToken cancellationToken)
    {
        if (
            (_kinds & kind) != DbCommandKinds.None
            && _match(command)
            && Interlocked.Exchange(ref _beforeNextCommand, value: null) is { } callback
        )
        {
            Volatile.Write(ref _fired, 1);

            Task race;

            using (ExecutionContext.SuppressFlow())
            {
                race = Task.Run(() => callback(cancellationToken), cancellationToken);
            }

            await race.ConfigureAwait(false);
        }
    }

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
