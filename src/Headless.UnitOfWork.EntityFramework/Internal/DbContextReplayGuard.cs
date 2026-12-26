// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;

namespace Headless.UnitOfWork.Internal;

/// <summary>
/// Makes every attempt of an owned <c>RunAsync(db, …)</c> block begin on an empty change tracker, and leaves the
/// tracker empty when the block did not commit: refuses a context that already tracks an entity, and clears what a
/// failed attempt left behind, before a replay and before the call returns. The rollback undoes the attempt's rows, but
/// not the tracker: a save that succeeded inside the attempt already accepted its changes, and every entity the block
/// edited keeps the edit in memory. A replay over that tracker reapplies a relative update to the edited value and
/// skips an absolute one as already saved, and the caller's next save would store the failed block's edits.
/// </summary>
/// <remarks>
/// <para>
/// EF Core's guidance for a user transaction under a retrying strategy is a new context per attempt. The block runs
/// on the caller's context, so the closest equivalent is a context with nothing tracked. An entity the caller tracked
/// before the block was read outside its transaction, so the block could save a stale value, and a replay could neither
/// restore nor drop it. The refusal does not depend on whether the call can replay, so a host whose strategy never
/// retries (SQLite in a test) fails as production does.
/// </para>
/// <para>
/// The empty start is an invariant: whatever the context tracks when an attempt ends, that attempt tracked, so
/// clearing the tracker after a rollback can never drop a change the caller made before the block. A committed block
/// keeps its entities: they match the stored rows, and the caller may go on using them. Deferring
/// <c>AcceptAllChanges</c> to the commit is not enough for a replay, because a block that saves twice would insert the
/// first save's rows again, and in-memory edits would still survive.
/// </para>
/// <para>
/// The guard owns only the context the block was run on. When a second context over the shared connection still tracks
/// an entity as the attempt fails, the fault is marked non-replayable and surfaces to the caller, because clearing
/// another context's tracker could drop changes its own caller is still holding. The unit knows a second context once
/// it joined, or, for a Headless context, once it started tracking an entity while the unit was active (its
/// change-tracker handler registers it). A plain <see cref="DbContext" /> that has not joined yet is unknown to the
/// unit, so what it tracked before its first lookup in the attempt does not stop a replay; the block has to track
/// through it only after it joined. A block that joined a live unit has no attempt of its own: its owner's guard
/// applies.
/// </para>
/// </remarks>
internal sealed class DbContextReplayGuard(DbContext db, bool replays, bool rehearses = false)
{
    private const int _MaxNamedTypes = 5;

    private const string _SiblingTrackedReason =
        "A second DbContext that joined the unit of work still tracks an entity, and a replay cannot clear another context's tracker. Track entities on the second context only inside the block after it joined, or keep its changes out of a block that can replay.";

    private bool _attempted;
    private IUnitOfWork? _lastUnit;

    /// <summary>
    /// Refuses a context that already tracks an entity. Runs once per owned call, before the execution strategy, so
    /// the refusal opens no transaction and never replays.
    /// </summary>
    /// <exception cref="InvalidOperationException">The context tracks an entity.</exception>
    public void ThrowIfTracksEntities()
    {
        if (db.ChangeTracker.Entries().Any())
        {
            throw new InvalidOperationException(_DescribeTracked(db));
        }
    }

    /// <summary>Runs before each owned attempt begins its unit.</summary>
    public void BeforeAttempt()
    {
        if (!replays)
        {
            return;
        }

        if (_attempted)
        {
            db.ChangeTracker.Clear();
        }

        _attempted = true;
    }

    /// <summary>Records the unit an owned attempt began, whose outcome decides what <see cref="AfterRun" /> does.</summary>
    public IUnitOfWork Began(IUnitOfWork unitOfWork)
    {
        _lastUnit = unitOfWork;

        return unitOfWork;
    }

    /// <summary>
    /// Runs once when the call ends, whatever its outcome. Clears the tracker unless the last attempt committed: after a
    /// rollback nothing the context tracks is stored, and after an in-doubt commit nobody knows. A block that joined a
    /// live unit began no attempt, so its owner's entities stay.
    /// </summary>
    public void AfterRun()
    {
        if (_lastUnit is null or { State: UnitOfWorkState.Completed })
        {
            return;
        }

        try
        {
            db.ChangeTracker.Clear();
        }
        catch (ObjectDisposedException)
        {
            // The block disposed its own context. Nothing can save through it, and the call's outcome must not be lost.
        }
    }

    /// <summary>
    /// Runs the block, marking its fault non-replayable when a second context's tracker cannot be restored. A rehearsing
    /// call checks a block that succeeded too, because the rehearsal rolls it back and runs it again.
    /// </summary>
    public async Task<TResult> RunAsync<TBlock, TResult>(
        IUnitOfWork unitOfWork,
        TBlock block,
        CancellationToken cancellationToken
    )
        where TBlock : struct, IUnitOfWorkBlock<TResult>
    {
        TResult result;

        try
        {
            result = await block.InvokeAsync(unitOfWork, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            _PreventRetryWhenSiblingTracks(unitOfWork);

            throw;
        }

        if (rehearses)
        {
            _PreventRetryWhenSiblingTracks(unitOfWork);
        }

        return result;
    }

    private void _PreventRetryWhenSiblingTracks(IUnitOfWork unitOfWork)
    {
        // No attempt began for a block that joined a live unit: its owner's block decides any replay.
        if (_attempted && DbContextUnitOfWorkBinding.HasSiblingContextWithTrackedEntities(unitOfWork))
        {
            unitOfWork.PreventRetry(_SiblingTrackedReason);
        }
    }

    private static string _DescribeTracked(DbContext db)
    {
        // Entries() detects changes only while AutoDetectChangesEnabled is on. Without this call, an edited entity
        // could still read as unchanged, and the message would offer the Clear() that drops the edit.
        db.ChangeTracker.DetectChanges();

        var tracked = db.ChangeTracker.Entries().ToList();
        var unsaved = tracked.Where(static entry => entry.State is not EntityState.Unchanged).ToList();
        var context = db.GetType().Name;

        // Never offer Clear() here: it would drop the caller's unsaved write.
        return unsaved.Count > 0
            ? $"{context} tracks unsaved changes to {_Name(unsaved)}, made before RunAsync began. RunAsync must begin on a context that tracks no entities, because a replay of the block cannot repeat a change made outside it. Move the write into the block: load, add, edit, or remove these entities inside it."
            : $"{context} already tracks {_Name(tracked)}, loaded or saved before RunAsync began. RunAsync must begin on a context that tracks no entities, because the block could save a value it read before its transaction. Load these entities inside the block, or before it with AsNoTracking() when you only read them. If nothing they hold is still needed, call ChangeTracker.Clear() before RunAsync and load them again inside the block.";
    }

    /// <summary>Names the count and the first few entity types in tracking order.</summary>
    private static string _Name(List<EntityEntry> entries)
    {
        var types = entries
            .Select(static entry => entry.Metadata.DisplayName())
            .Distinct(StringComparer.Ordinal)
            .ToList();
        var named = string.Join(", ", types.Take(_MaxNamedTypes));

        if (types.Count > _MaxNamedTypes)
        {
            named += $", and {(types.Count - _MaxNamedTypes).ToString(CultureInfo.InvariantCulture)} more";
        }

        var count =
            entries.Count == 1 ? "1 entity" : $"{entries.Count.ToString(CultureInfo.InvariantCulture)} entities";

        return $"{count} ({named})";
    }
}
