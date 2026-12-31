// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.UnitOfWork;
using Headless.UnitOfWork.Internal;

namespace Headless.Authentication.InMemory;

#pragma warning disable MA0048 // The two row views belong together: one writes at once, the other when a unit commits.

/// <summary>
/// The rows a store operation reads and writes. An operation written against this runs unchanged on the committed rows
/// or inside a unit of work. Use it only while holding the store's lock.
/// </summary>
internal interface IRowView<TRow>
    where TRow : class
{
    IEnumerable<TRow> Rows { get; }

    TRow? Find(Guid id);

    /// <summary>
    /// Replaces a row with what <paramref name="change" /> returns for its current value. A unit runs it again at commit
    /// on the row as it is then, so a change must keep what others wrote and must not fail.
    /// </summary>
    void Write(Guid id, Func<TRow?, TRow?> change);
}

/// <summary>The committed rows; a write takes effect at once.</summary>
internal sealed class CommittedRows<TRow>(Dictionary<Guid, TRow> rows, Action makeRoom) : IRowView<TRow>
    where TRow : class
{
    public IEnumerable<TRow> Rows => rows.Values;

    public IEnumerable<TRow> Except(IReadOnlyDictionary<Guid, TRow> hidden) =>
        rows.Where(row => !hidden.ContainsKey(row.Key)).Select(static row => row.Value);

    public TRow? Find(Guid id) => rows.GetValueOrDefault(id);

    public void Write(Guid id, Func<TRow?, TRow?> change)
    {
        var current = Find(id);

        if (change(current) is not { } next)
        {
            return;
        }

        if (current is null)
        {
            makeRoom();
        }

        rows[id] = next;
    }
}

/// <summary>
/// One unit's uncommitted writes over the committed rows, kept as unit-local state. The unit sees its own writes, no one
/// else does, and they reach the committed rows only when the unit completes.
/// </summary>
internal sealed class StagedRows<TRow> : IRowView<TRow>, IUnitOfWorkCommitApply
    where TRow : class
{
    private readonly CommittedRows<TRow> _committed;
    private readonly Lock _gate;
    private readonly Dictionary<Guid, TRow> _own = [];
    private readonly List<(Guid Id, Func<TRow?, TRow?> Change)> _changes = [];

    private StagedRows(CommittedRows<TRow> committed, Lock gate)
    {
        _committed = committed;
        _gate = gate;
    }

    public IEnumerable<TRow> Rows => _committed.Except(_own).Concat(_own.Values);

    public static StagedRows<TRow> Join(IUnitOfWork unitOfWork, CommittedRows<TRow> committed, Lock gate)
    {
        return unitOfWork.GetOrAdd((committed, gate), static (_, state) =>
            new StagedRows<TRow>(state.committed, state.gate)
        );
    }

    public TRow? Find(Guid id) => _own.GetValueOrDefault(id) ?? _committed.Find(id);

    public void Write(Guid id, Func<TRow?, TRow?> change)
    {
        if (change(Find(id)) is not { } next)
        {
            return;
        }

        _own[id] = next;
        _changes.Add((id, change));
    }

    /// <summary>
    /// Runs this unit's changes to one row again on the row as it is committed now, so what others committed since the
    /// first change shows through.
    /// </summary>
    public void Rebase(Guid id)
    {
        if (!_own.Remove(id))
        {
            return;
        }

        foreach (var (changedId, change) in _changes)
        {
            if (changedId == id && change(Find(id)) is { } next)
            {
                _own[id] = next;
            }
        }
    }

    /// <summary>
    /// Runs every staged change of this unit again on the latest committed rows, so commits from other writers show
    /// through before a multi-row read or mutation.
    /// </summary>
    public void RebaseAll()
    {
        if (_own.Count == 0)
        {
            return;
        }

        _own.Clear();

        foreach (var (changedId, change) in _changes)
        {
            if (change(Find(changedId)) is { } next)
            {
                _own[changedId] = next;
            }
        }
    }

    // Applied when the unit commits, before any OnCompleted callback runs, so a callback sees the committed rows
    // whatever order it was registered in.
    void IUnitOfWorkCommitApply.ApplyBeforeCompletionDrain()
    {
        lock (_gate)
        {
            foreach (var (id, change) in _changes)
            {
                _committed.Write(id, change);
            }
        }
    }
}

/// <summary>The check the in-memory stores run before they write inside a unit of work.</summary>
internal static class InMemoryEnlistment
{
    public static void Validate(IUnitOfWork unitOfWork, string service)
    {
        if (unitOfWork.Resource is IRelationalUnitOfWorkResource)
        {
            throw new InvalidOperationException(
                "The unit of work runs on a database transaction, but Headless.Authentication.InMemory keeps its rows in "
                    + "process memory, which cannot commit or roll back with it. Use a resource-less unit "
                    + $"(IUnitOfWorkFactory.RunAsync with no database), or call {service}, which commits on its own."
            );
        }
    }
}
