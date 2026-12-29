// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data;
using System.Data.Common;
using System.Runtime.CompilerServices;
using Headless.Checks;
using Headless.UnitOfWork.Internal;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;

namespace Headless.UnitOfWork;

/// <summary>
/// The <see cref="DbContext" /> → <see cref="IUnitOfWork" /> binding: <c>Enlist(db, transaction)</c>
/// and <c>RunAsync(db, …)</c> record the unit so the save pipeline, a domain-event handler, or a nested
/// <c>RunAsync(db, …)</c> reaches the unit that owns the context's transaction. Exposed to consumers through
/// <see cref="HeadlessDbContextUnitOfWorkExtensions" />.
/// </summary>
/// <remarks>
/// A second context built over the connection of a context that carries an EF unit joins that unit on lookup:
/// it adopts the unit's transaction (<c>UseTransaction</c>) and hands back the owner's handle, which is how two
/// <see cref="DbContext" /> types over one database commit atomically. The join is derived from the connection
/// binding on every lookup rather than recorded against the second context, so a pooled or reused context never
/// carries a unit it no longer shares a connection with; the adopted transaction is released when the unit ends.
/// </remarks>
internal static class DbContextUnitOfWorkBinding
{
    public const string AlreadyBoundMessage =
        "This DbContext already carries an active unit of work. Run the block with RunAsync(db, …) to join it, or pass that unit to the code that needs it (read it with db.UnitOfWork()), instead of beginning a second one on the same context.";

    public const string SharedConnectionBoundMessage =
        "The connection beneath this DbContext already carries an active unit of work begun on another DbContext over the same connection. Run the block with RunAsync(db, …) to join it, or read it with db.UnitOfWork(), instead of beginning a second one on the same connection.";

    public const string ConnectionBoundMessage =
        "The connection beneath this DbContext already carries an active unit of work that was begun on the connection itself (a raw-ADO Enlist or RunAsync). An EF block can neither own nor join it, because the context would begin a second transaction on that connection. Begin the EF unit of work first and let the raw-ADO code join it with RunAsync(connection, …), or run this work as a raw-ADO block on that unit.";

    public const string ForeignTransactionMessage =
        "The connection beneath this DbContext carries an active unit of work, but the context already uses a different transaction, so it cannot join that unit. Do not begin a transaction on a context that shares a unit of work's connection; let it join the unit through RunAsync(db, …) or db.UnitOfWork().";

    private static readonly UnitOfWorkBinding<DbContext> _Binding = new();

    private static readonly ConditionalWeakTable<DbContext, SharedConnectionContexts> _SiblingOwners = [];
    private static readonly Lock _SiblingOwnersGate = new();

    // Incremented after each EF unit binding so change-tracker hot paths skip connection lookups and weak-table
    // probes whenever no new EF unit has been bound since the context last checked.
    private static long _bindGeneration;

    /// <summary>Monotonic count of EF unit bindings; zero while no EF unit has ever been bound in this process.</summary>
    public static long BindGeneration => Volatile.Read(ref _bindGeneration);

    /// <summary>
    /// Records the unit bound to <paramref name="db" />, and to the connection beneath it, so a block run on
    /// that connection (<c>RunAsync(connection, …)</c> from a raw-ADO helper, or <c>RunAsync(other, …)</c> on
    /// another context over the same connection) joins the same unit.
    /// </summary>
    public static void Bind(DbContext db, IUnitOfWork unit)
    {
        DbConnectionUnitOfWorkBinding.Bind(db.Database.GetDbConnection(), unit);
        _Binding.Bind(db, unit);
        Interlocked.Increment(ref _bindGeneration);
    }

    /// <summary>
    /// Drops the unit bound to <paramref name="db" /> when the context is disposed, and the same unit's binding of
    /// the connection beneath it when EF owns that connection. A disposed context cannot host the unit's work, and a
    /// pooled instance is leased again: a handle its caller never completed would otherwise make every later lease
    /// refuse to begin or save with "already carries an active unit of work". The unit itself is left alone, so
    /// whoever still holds the handle can finish it. A connection the application supplied may still carry the unit
    /// for raw-ADO work after the context is gone, so its binding stays.
    /// </summary>
    public static void Unbind(DbContext db)
    {
        if (Volatile.Read(ref _bindGeneration) == 0)
        {
            return;
        }

        UnregisterSibling(db);

        if (_Binding.Unbind(db) is not { } unit)
        {
            return;
        }

        var configuredConnection = RelationalOptionsExtension.Extract(db.GetService<IDbContextOptions>()).Connection;

        if (configuredConnection is null)
        {
            DbConnectionUnitOfWorkBinding.Unbind(db.Database.GetDbConnection(), unit);
        }
    }

    /// <summary>
    /// Removes <paramref name="db" /> from any active unit's shared-connection sibling set so a pooled context
    /// returned to its pool is never inspected or modified across threads on a later lease.
    /// </summary>
    public static void UnregisterSibling(DbContext db)
    {
        SharedConnectionContexts? shared;

        lock (_SiblingOwnersGate)
        {
            _SiblingOwners.TryGetValue(db, out shared);
        }

        shared?.Unregister(db);
    }

    internal static void TrackSiblingOwner(DbContext db, SharedConnectionContexts shared)
    {
        lock (_SiblingOwnersGate)
        {
            _SiblingOwners.AddOrUpdate(db, shared);
        }
    }

    internal static void UntrackSiblingOwner(DbContext db, SharedConnectionContexts expected)
    {
        lock (_SiblingOwnersGate)
        {
            if (_SiblingOwners.TryGetValue(db, out var current) && ReferenceEquals(current, expected))
            {
                _SiblingOwners.Remove(db);
            }
        }
    }

    /// <summary>
    /// Gets the unit that owns <paramref name="db" />'s transaction: the unit bound to the context, or the EF unit
    /// bound to the connection beneath it, which the context joins by adopting its transaction. A terminal unit,
    /// or an owned unit whose transaction already ended, is ignored and evicted.
    /// </summary>
    /// <exception cref="InvalidOperationException">
    /// The connection carries an EF unit but the context already uses a different transaction.
    /// </exception>
    public static bool TryGet(DbContext db, out IUnitOfWork unit)
    {
        if (_Binding.TryGet(db, out unit))
        {
            return true;
        }

        if (
            !db.Database.IsRelational()
            || !DbConnectionUnitOfWorkBinding.TryGet(db.Database.GetDbConnection(), out var connectionUnit)
            || connectionUnit.Resource is not EfUnitOfWorkResource { IsTransactionCompleted: false } resource
        )
        {
            return false;
        }

        _JoinConnectionUnit(db, resource);
        unit = connectionUnit;

        return true;
    }

    /// <summary>
    /// Resolves the unit for <c>RunAsync</c>. A stale owned unit is abandoned before a new begin, but an
    /// observed unit that still awaits completion goes to the runner, which refuses to join its ended transaction.
    /// </summary>
    /// <exception cref="InvalidOperationException">
    /// The connection carries a raw-ADO unit or an EF unit on a different transaction than this context.
    /// </exception>
    public static async ValueTask<IUnitOfWork?> TryGetForRunAsync(
        DbContext db,
        UnitOfWorkScopeOption scopeOption,
        IsolationLevel isolation,
        bool hasReplayPolicy
    )
    {
        if (await _Binding.TryGetAsync(db).ConfigureAwait(false) is { } own)
        {
            return own;
        }

        if (!db.Database.IsRelational())
        {
            return null;
        }

        var connectionUnit = await DbConnectionUnitOfWorkBinding
            .TryGetAsync(db.Database.GetDbConnection())
            .ConfigureAwait(false);

        if (connectionUnit is null)
        {
            return null;
        }

        if (connectionUnit.Resource is not EfUnitOfWorkResource resource)
        {
            throw new InvalidOperationException(ConnectionBoundMessage);
        }

        // A refused call must leave a sibling context free of the owner's transaction.
        if (
            scopeOption == UnitOfWorkScopeOption.JoinIfActive
            && !resource.IsTransactionCompleted
            && UnitOfWorkRunner.CanHonorJoin(connectionUnit, isolation, hasReplayPolicy)
        )
        {
            _JoinConnectionUnit(db, resource);
        }

        return connectionUnit;
    }

    /// <summary>
    /// Whether <paramref name="db" /> reaches its unit only through the connection it shares with the context
    /// the unit was bound to, rather than through a binding of its own. The save pipeline replays its own save
    /// without re-running the handlers that saved through such a sibling, so it needs to tell the two apart.
    /// Leaves transaction adoption to the binding lookup used to join the unit.
    /// </summary>
    public static bool IsJoinedThroughConnection(DbContext db)
    {
        return db.Database.IsRelational()
            && !_Binding.TryGet(db, out _)
            && DbConnectionUnitOfWorkBinding.TryGet(db.Database.GetDbConnection(), out var connectionUnit)
            && connectionUnit.Resource is EfUnitOfWorkResource;
    }

    /// <summary>
    /// Makes the active EF unit over <paramref name="db" />'s connection aware of <paramref name="db" /> for the
    /// replay decision, without joining it: the context does not adopt the unit's transaction. Called from a change
    /// tracker handler when a context starts tracking an entity, so a context that tracked something in an attempt
    /// before it ever looked the unit up still stops the replay (see <see cref="HasSiblingContextWithTrackedEntities" />).
    /// </summary>
    /// <returns>
    /// The unit that now knows about <paramref name="db" />, or that <paramref name="db" /> is bound to itself;
    /// <see langword="null" /> when no active EF unit runs over the connection.
    /// </returns>
    /// <remarks>
    /// Runs once per tracked entity until it returns a unit, so the path without a unit reads two weak-table
    /// entries and allocates nothing. It never evicts, abandons, or throws, because it runs inside EF's tracking
    /// call. The context the unit is bound to is left out: the replay guard clears that tracker itself.
    /// </remarks>
    public static IUnitOfWork? RegisterTrackingContext(DbContext db)
    {
        if (Volatile.Read(ref _bindGeneration) == 0 || !db.Database.IsRelational())
        {
            return null;
        }

#pragma warning disable CA2000 // False positive: the lookups hand back units the binding already holds; whoever began them ends them.
        if (
            !DbConnectionUnitOfWorkBinding.TryPeek(db.Database.GetDbConnection(), out var unit)
            || unit.Resource is not EfUnitOfWorkResource { IsTransactionCompleted: false } resource
        )
        {
            return null;
        }

        if (_Binding.TryPeek(db, out var own) && ReferenceEquals(own, unit))
        {
            return unit;
        }
#pragma warning restore CA2000

        if (unit.State != UnitOfWorkState.Active)
        {
            return null;
        }

        resource.GetOrCreateSharedContexts().Register(db);

        return unit;
    }

    /// <summary>
    /// Whether a context other than the block's own, over the unit's connection, still tracks an entity: one that
    /// joined the unit, or one <see cref="RegisterTrackingContext" /> made the unit aware of. The unit's rollback
    /// undoes such a context's rows but not its tracker, and the replay guard resets only the context the block was
    /// run on, so a replayed block would read the failed attempt's edits back from that tracker: a relative update
    /// would apply twice, an absolute one would be skipped as already saved, and an added row would be saved twice.
    /// A sibling that tracked nothing (a no-tracking read, a set-based update) leaves nothing to replay over.
    /// </summary>
    public static bool HasSiblingContextWithTrackedEntities(IUnitOfWork unit)
    {
        // A unit the block already ended accepts no state lookup, and is never replayed.
        if (
            unit.State is not UnitOfWorkState.Active
            || unit.Resource is not EfUnitOfWorkResource { IsTransactionCompleted: false } resource
        )
        {
            return false;
        }

        return resource.HasSiblingContextWithTrackedEntities();
    }

    /// <summary>
    /// Throws the catalogued refusal when <paramref name="db" />, or the connection beneath it, already carries
    /// a live unit: two units cannot own one transaction, and the callee is meant to join or be handed it. The
    /// cases carry different remedies, because only an EF unit can be joined from EF. Never adopts a transaction:
    /// a refused begin must leave the context as it found it.
    /// </summary>
    public static void ThrowIfBound(DbContext db)
    {
        if (_Binding.TryGet(db, out _))
        {
            throw new InvalidOperationException(AlreadyBoundMessage);
        }

        if (
            db.Database.IsRelational()
            && DbConnectionUnitOfWorkBinding.TryGet(db.Database.GetDbConnection(), out var connectionUnit)
        )
        {
            throw new InvalidOperationException(_BoundConnectionMessage(connectionUnit));
        }
    }

    /// <summary><see cref="ThrowIfBound" /> for a begin: a stale unit is abandoned, not left to the background, first.</summary>
    public static async ValueTask ThrowIfBoundAsync(DbContext db)
    {
        if (await _Binding.TryGetAsync(db).ConfigureAwait(false) is not null)
        {
            throw new InvalidOperationException(AlreadyBoundMessage);
        }

        if (
            db.Database.IsRelational()
            && await DbConnectionUnitOfWorkBinding.TryGetAsync(db.Database.GetDbConnection()).ConfigureAwait(false)
                is { } connectionUnit
        )
        {
            throw new InvalidOperationException(_BoundConnectionMessage(connectionUnit));
        }
    }

    private static string _BoundConnectionMessage(IUnitOfWork connectionUnit)
    {
        return connectionUnit.Resource is EfUnitOfWorkResource ? SharedConnectionBoundMessage : ConnectionBoundMessage;
    }

    private static void _JoinConnectionUnit(DbContext db, EfUnitOfWorkResource resource)
    {
        var current = db.Database.CurrentTransaction;

        if (current is not null && !ReferenceEquals(current.GetDbTransaction(), resource.Transaction))
        {
            throw new InvalidOperationException(ForeignTransactionMessage);
        }

        resource.GetOrCreateSharedContexts().Join(db, current);
    }
}

/// <summary>
/// Tracks every joined or registered sibling context for replay. When the unit ends, releases only the transaction
/// wrappers created by the framework for those contexts before completion or failure callbacks run.
/// </summary>
internal sealed class SharedConnectionContexts(DbTransaction transaction) : IDisposable
{
    private readonly record struct SiblingEntry(DbContextId ContextId, IDbContextTransaction? Adopted);

    private readonly Lock _gate = new();

    private readonly Dictionary<DbContext, SiblingEntry> _contexts = [with(ReferenceEqualityComparer.Instance)];

    private bool _disposed;

    public void Join(DbContext db, IDbContextTransaction? current)
    {
        lock (_gate)
        {
            Ensure.NotDisposed(_disposed, this);

            var contextId = db.ContextId;

            if (current is null)
            {
                _contexts[db] = new SiblingEntry(contextId, db.Database.UseTransaction(transaction));
            }
            else if (_contexts.TryGetValue(db, out var existing) && existing.ContextId == contextId)
            {
                // A pre-existing wrapper belongs to the caller. Keep any framework-owned wrapper from an earlier join
                // on this same lease.
            }
            else
            {
                _contexts[db] = new SiblingEntry(contextId, Adopted: null);
            }

            DbContextUnitOfWorkBinding.TrackSiblingOwner(db, this);
        }
    }

    /// <summary>
    /// Adds a context that tracks through the unit's connection without having joined it. It adopts nothing,
    /// so there is no wrapper to release; a later join replaces the entry with the wrapper it creates.
    /// </summary>
    public void Register(DbContext db)
    {
        lock (_gate)
        {
            // A unit that is ending replays nothing, so a late registration has nothing to stop.
            if (!_disposed)
            {
                var contextId = db.ContextId;

                if (!_contexts.TryGetValue(db, out var existing) || existing.ContextId != contextId)
                {
                    _contexts[db] = new SiblingEntry(contextId, Adopted: null);
                }

                DbContextUnitOfWorkBinding.TrackSiblingOwner(db, this);
            }
        }
    }

    /// <summary>Removes a sibling context that was disposed or returned to its pool while the unit remains active.</summary>
    public void Unregister(DbContext db)
    {
        lock (_gate)
        {
            _contexts.Remove(db);
            DbContextUnitOfWorkBinding.UntrackSiblingOwner(db, this);
        }
    }

    public bool AnyTracksEntities()
    {
        // Hold _gate while inspecting siblings so Unregister(db) cannot return a pooled context to another
        // request mid-inspection. Copy to a snapshot first because Entries() can trigger DetectChanges -> Register.
        lock (_gate)
        {
            if (_disposed || _contexts.Count == 0)
            {
                return false;
            }

            KeyValuePair<DbContext, SiblingEntry>[] snapshot = [.. _contexts];

            foreach (var (db, entry) in snapshot)
            {
                if (db.ContextId != entry.ContextId)
                {
                    continue;
                }

                try
                {
                    // Probe db.Database first: ContextId does not check disposal, whereas Database throws
                    // ObjectDisposedException for both disposed and idle-in-pool contexts.
                    _ = db.Database;

                    if (db.ChangeTracker.Entries().Any())
                    {
                        return true;
                    }
                }
                catch (ObjectDisposedException)
                {
                    // A context disposed or returned to its pool cannot serve the replay, which builds its own.
                }
            }

            return false;
        }
    }

    public void Dispose()
    {
        // Hold _gate while detaching adopted wrappers so Unregister(db) cannot return a pooled context to another
        // request while Dispose is still clearing its CurrentTransaction.
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;

            foreach (var (db, entry) in _contexts)
            {
                DbContextUnitOfWorkBinding.UntrackSiblingOwner(db, this);

                if (entry.Adopted is null || db.ContextId != entry.ContextId)
                {
                    continue;
                }

                try
                {
                    // The context may have replaced the wrapper while keeping the same underlying transaction.
                    if (ReferenceEquals(db.Database.CurrentTransaction, entry.Adopted))
                    {
                        db.Database.UseTransaction(transaction: null);
                    }
                }
                catch (ObjectDisposedException)
                {
                    // The context's scope ended before the unit did: there is no reference left to release.
                }
            }

            _contexts.Clear();
        }
    }
}
