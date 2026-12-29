// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;
using System.Runtime.CompilerServices;

namespace Headless.UnitOfWork.Internal;

/// <summary>
/// The <see cref="DbConnection" /> → <see cref="IUnitOfWork" /> binding shared by every provider that begins
/// on, enlists, or wraps a connection — the raw-ADO providers directly, and the EF provider for the connection
/// underneath its context, so a block run on that connection joins the context's unit.
/// </summary>
internal static class DbConnectionUnitOfWorkBinding
{
    public const string AlreadyBoundMessage =
        "This connection already carries an active unit of work. Run the block with RunAsync(connection, …) to join it, or pass that unit to the code that needs it (read it with connection.UnitOfWork()), instead of beginning a second one on the same connection.";

    private static readonly UnitOfWorkBinding<DbConnection> _Binding = new();
    private static readonly ConditionalWeakTable<DbConnection, StrongBox<long>> _Generations = [];

    public static void Bind(DbConnection connection, IUnitOfWork unit)
    {
        var generation = _NextGeneration(connection);

        if (unit.Resource is IConnectionBindingResource resource)
        {
            resource.AttachBinding(generation);
        }

        _Binding.Bind(connection, unit);
    }

    public static long CurrentGeneration(DbConnection connection)
    {
        return _Generations.TryGetValue(connection, out var box) ? Volatile.Read(ref box.Value) : 0;
    }

    public static bool IsCurrent(DbConnection connection, long bindingGeneration)
    {
        return CurrentGeneration(connection) == bindingGeneration;
    }

    private static long _NextGeneration(DbConnection connection)
    {
        var box = _Generations.GetOrCreateValue(connection);

        return Interlocked.Increment(ref box.Value);
    }

    public static bool TryGet(DbConnection connection, out IUnitOfWork unit) => _Binding.TryGet(connection, out unit);

    /// <summary>Reads the active unit bound to <paramref name="connection" /> without evicting, abandoning, or throwing.</summary>
    public static bool TryPeek(DbConnection connection, out IUnitOfWork unit) => _Binding.TryPeek(connection, out unit);

    /// <summary>Removes the binding of <paramref name="connection" /> when it is still bound to <paramref name="unit" />.</summary>
    public static void Unbind(DbConnection connection, IUnitOfWork unit) => _Binding.Unbind(connection, unit);

    /// <summary>The lookup for a caller about to begin on <paramref name="connection" />: a stale unit is abandoned before this returns.</summary>
    public static ValueTask<IUnitOfWork?> TryGetAsync(DbConnection connection) => _Binding.TryGetAsync(connection);

    /// <summary>Throws the catalogued refusal when <paramref name="connection" /> already carries a live unit.</summary>
    public static void ThrowIfBound(DbConnection connection)
    {
        if (TryGet(connection, out _))
        {
            throw new InvalidOperationException(AlreadyBoundMessage);
        }
    }

    /// <summary><see cref="ThrowIfBound" /> for a begin: a stale unit's rollback and connection close finish first.</summary>
    public static async ValueTask ThrowIfBoundAsync(DbConnection connection)
    {
        if (await TryGetAsync(connection).ConfigureAwait(false) is not null)
        {
            throw new InvalidOperationException(AlreadyBoundMessage);
        }
    }
}
