// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.ChangeTracking.Internal;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;

#pragma warning disable EF1001 // EF Core has no public way to accept one entry's changes, or to put original values back without materializing them.

namespace Headless.EntityFramework;

/// <summary>
/// Hides the pending changes of a context from the save that writes its deferred audit rows, then puts them back.
/// </summary>
/// <remarks>
/// Each tracking entry is kept, not only its entity: shadow keys, shadow values, and original values live in the entry,
/// and <see cref="DbContext.Entry(object)"/> on a detached entity returns a new one without them.
/// </remarks>
internal sealed class PendingEntriesSnapshot
{
    // Deleted entries come first, because Restore needs that order and Hide the reverse one.
    private readonly List<PendingEntry> _entries;

    private PendingEntriesSnapshot(List<PendingEntry> entries) => _entries = entries;

    public static PendingEntriesSnapshot Capture(DbContext context)
    {
        List<PendingEntry> deleted = [];
        List<PendingEntry> others = [];

        foreach (var entry in context.ChangeTracker.Entries())
        {
            switch (entry.State)
            {
                case EntityState.Deleted:
                    deleted.Add(new(entry, entry.State, EntryValuesSnapshot.Capture(entry.GetInfrastructure())));
                    break;
                case EntityState.Modified:
                    others.Add(new(entry, entry.State, EntryValuesSnapshot.Capture(entry.GetInfrastructure())));
                    break;
                case EntityState.Added:
                    others.Add(new(entry, entry.State, Values: null));
                    break;
            }
        }

        deleted.AddRange(others);

        return new(deleted);
    }

    public void Hide()
    {
        for (var i = _entries.Count - 1; i >= 0; i--)
        {
            _entries[i].Hide();
        }

        _CorrectChangedCount();
    }

    public void Restore()
    {
        foreach (var entry in _entries)
        {
            entry.Restore();
        }

        _CorrectChangedCount();
    }

    // EF Core can count an entry with a complex collection twice when its state changes. HasChanges reads that count, and
    // a save that finds zero writes nothing.
    private void _CorrectChangedCount()
    {
        if (_entries is not [var first, ..])
        {
            return;
        }

        var stateManager = first.Entry.GetInfrastructure().StateManager;
        stateManager.ChangedCount = stateManager.GetCountForState(
            added: true,
            modified: true,
            deleted: true,
            returnSharedIdentity: true
        );
    }

    private sealed record PendingEntry(EntityEntry Entry, EntityState State, EntryValuesSnapshot? Values)
    {
        public void Hide()
        {
            var internalEntry = Entry.GetInfrastructure();

            if (State == EntityState.Deleted)
            {
                // Not Detached: attaching a removed child again would put it back into its parent's collection.
                Entry.State = EntityState.Unchanged;
                Values?.AcceptCurrentValues(internalEntry);
            }
            else if (internalEntry.SharedIdentityEntry is not null)
            {
                // The entry took over the key of a deleted one, and only one of the two can be hidden as unchanged. It
                // leaves while the other is still deleted, or EF Core forgets that the two belong together.
                Entry.State = EntityState.Detached;
            }
            else if (State == EntityState.Modified)
            {
                _AcceptChanges(internalEntry);
            }
            else
            {
                Entry.State = EntityState.Unchanged;
            }
        }

        public void Restore()
        {
            var internalEntry = Entry.GetInfrastructure();

            // modifyProperties: false, because EntityEntry.State = Modified marks every property as changed.
            internalEntry.SetEntityState(State, modifyProperties: false);
            Values?.RestoreOriginalValues(internalEntry);

            if (State == EntityState.Modified)
            {
                Values?.RestoreModifiedFlags(internalEntry);

                // Putting a complex collection back runs EF Core's change detection, which takes an entry without a
                // changed property back to Unchanged. An owner whose owned value was replaced is such an entry.
                if (internalEntry.EntityState != EntityState.Modified)
                {
                    internalEntry.SetEntityState(EntityState.Modified, modifyProperties: false);
                }
            }
        }

        // EntityEntry.State = Unchanged rejects the changes instead: it writes the original values back into the live
        // entity and throws for a nullable value object whose constructor validates.
        private static void _AcceptChanges(InternalEntityEntry entry)
        {
            foreach (var complexEntry in entry.GetFlattenedComplexEntries().ToArray())
            {
                if (complexEntry.EntityState != EntityState.Detached)
                {
                    complexEntry.SetEntityState(EntityState.Detached);
                }
            }

            entry.SetEntityState(EntityState.Unchanged, acceptChanges: true);
        }
    }

    private sealed record EntryValuesSnapshot(
        List<ScalarOriginalSnapshot>? ScalarOriginals,
        List<IProperty>? ModifiedScalars,
        List<NullableComplexOriginalSnapshot>? NullableComplexOriginals,
        List<ComplexCollectionSnapshot>? ComplexCollections
    )
    {
        public static EntryValuesSnapshot Capture(InternalEntryBase internalEntry)
        {
            List<ScalarOriginalSnapshot>? scalarOriginals = null;
            List<IProperty>? modifiedScalars = null;
            List<NullableComplexOriginalSnapshot>? nullableComplexOriginals = null;
            List<ComplexCollectionSnapshot>? complexCollections = null;

            var structuralType = internalEntry.StructuralType;

            foreach (var property in structuralType.GetFlattenedProperties())
            {
                if (internalEntry.CanHaveOriginalValue(property))
                {
                    var originalValue = internalEntry.GetOriginalValue(property);

                    if (originalValue is not null || _IsNullableClrType(property.ClrType))
                    {
                        (scalarOriginals ??= []).Add(new(property, originalValue));
                    }
                }

                if (internalEntry.IsModified(property))
                {
                    (modifiedScalars ??= []).Add(property);
                }
            }

            foreach (var complexProperty in structuralType.GetFlattenedComplexProperties())
            {
                if (!complexProperty.IsCollection)
                {
                    if (complexProperty.IsNullable && internalEntry.CanHaveOriginalValue(complexProperty))
                    {
                        (nullableComplexOriginals ??= []).Add(
                            new(complexProperty, internalEntry.GetOriginalValue(complexProperty))
                        );
                    }

                    continue;
                }

                (complexCollections ??= []).Add(ComplexCollectionSnapshot.Capture(internalEntry, complexProperty));
            }

            return new(scalarOriginals, modifiedScalars, nullableComplexOriginals, complexCollections);
        }

        /// <summary>Makes the current values the original ones, so a change detection finds nothing to report.</summary>
        public void AcceptCurrentValues(InternalEntryBase internalEntry)
        {
            foreach (var scalar in ScalarOriginals ?? [])
            {
                internalEntry.SetOriginalValue(
                    scalar.Metadata,
                    internalEntry.GetCurrentValue(scalar.Metadata),
                    index: -1,
                    skipChangeDetection: true
                );
            }

            foreach (var nullableComplex in NullableComplexOriginals ?? [])
            {
                internalEntry.SetOriginalValue(
                    nullableComplex.Metadata,
                    internalEntry[nullableComplex.Metadata],
                    index: -1,
                    skipChangeDetection: true
                );
            }

            foreach (var collection in ComplexCollections ?? [])
            {
                collection.AcceptCurrentValues(internalEntry);
            }
        }

        public void RestoreOriginalValues(InternalEntryBase internalEntry)
        {
            if (ScalarOriginals is not null)
            {
                foreach (var scalar in ScalarOriginals)
                {
                    internalEntry.SetOriginalValue(
                        scalar.Metadata,
                        scalar.OriginalValue,
                        index: -1,
                        skipChangeDetection: true
                    );
                }
            }

            if (NullableComplexOriginals is not null)
            {
                foreach (var nullableComplex in NullableComplexOriginals)
                {
                    internalEntry.SetOriginalValue(
                        nullableComplex.Metadata,
                        nullableComplex.OriginalValue,
                        index: -1,
                        skipChangeDetection: true
                    );
                }
            }

            if (ComplexCollections is not null)
            {
                foreach (var collection in ComplexCollections)
                {
                    collection.RestoreOriginalValues(internalEntry);
                }
            }
        }

        public void RestoreModifiedFlags(InternalEntryBase internalEntry)
        {
            if (ModifiedScalars is not null)
            {
                foreach (var property in ModifiedScalars)
                {
                    internalEntry.SetPropertyModified(property, changeState: true, isModified: true);
                }
            }

            if (ComplexCollections is not null)
            {
                foreach (var collection in ComplexCollections)
                {
                    collection.RestoreModifiedFlags(internalEntry);
                }
            }
        }

        private static bool _IsNullableClrType(Type type)
        {
            return !type.IsValueType || Nullable.GetUnderlyingType(type) is not null;
        }
    }

    private sealed record ScalarOriginalSnapshot(IProperty Metadata, object? OriginalValue);

    private sealed record NullableComplexOriginalSnapshot(IComplexProperty Metadata, object? OriginalValue);

    private sealed record ComplexCollectionSnapshot(
        IComplexProperty Metadata,
        bool IsModified,
        bool HasOriginal,
        IList? OriginalList,
        List<EntryValuesSnapshot?>? OriginalElements,
        List<EntryValuesSnapshot?>? CurrentElements
    )
    {
        public static ComplexCollectionSnapshot Capture(
            InternalEntryBase internalEntry,
            IComplexProperty complexProperty
        )
        {
            var isModified = internalEntry.IsModified(complexProperty);
            var hasOriginal = internalEntry.CanHaveOriginalValue(complexProperty);
            IList? originalList = null;
            List<EntryValuesSnapshot?>? originalElements = null;

            if (hasOriginal && internalEntry.EntityState != EntityState.Added)
            {
                var rawOriginal = (IList?)internalEntry.GetOriginalValue(complexProperty);

                if (rawOriginal is not null)
                {
                    originalList = new List<object?>(rawOriginal.Count);
                    originalElements = [with(rawOriginal.Count)];

                    for (var i = 0; i < rawOriginal.Count; i++)
                    {
                        var item = rawOriginal[i];
                        originalList.Add(item);

                        if (item is null)
                        {
                            originalElements.Add(null);
                        }
                        else
                        {
                            var origEntry = internalEntry.GetComplexCollectionOriginalEntry(complexProperty, i);
                            originalElements.Add(EntryValuesSnapshot.Capture(origEntry));
                        }
                    }
                }
            }

            List<EntryValuesSnapshot?>? currentElements = null;

            if (internalEntry.EntityState != EntityState.Deleted && internalEntry[complexProperty] is IList currentList)
            {
                currentElements = [with(currentList.Count)];

                for (var i = 0; i < currentList.Count; i++)
                {
                    if (currentList[i] is null)
                    {
                        currentElements.Add(null);
                    }
                    else
                    {
                        var currEntry = internalEntry.GetComplexCollectionEntry(complexProperty, i);
                        currentElements.Add(EntryValuesSnapshot.Capture(currEntry));
                    }
                }
            }

            return new(complexProperty, isModified, hasOriginal, originalList, originalElements, currentElements);
        }

        public void AcceptCurrentValues(InternalEntryBase internalEntry)
        {
            if (!HasOriginal)
            {
                return;
            }

            _DetachEntries(internalEntry.GetComplexCollectionEntries(Metadata));
            _DetachEntries(internalEntry.GetComplexCollectionOriginalEntries(Metadata));

            // A copy, because the original list must not change with the live one.
            var current = internalEntry[Metadata] is IList list ? list.Cast<object?>().ToList() : null;
            internalEntry.SetOriginalValue(Metadata, current, index: -1, skipChangeDetection: true);
        }

        public void RestoreOriginalValues(InternalEntryBase internalEntry)
        {
            if (!HasOriginal)
            {
                return;
            }

            _DetachEntries(internalEntry.GetComplexCollectionEntries(Metadata));
            _DetachEntries(internalEntry.GetComplexCollectionOriginalEntries(Metadata));

            internalEntry.SetOriginalValue(Metadata, OriginalList, index: -1, skipChangeDetection: true);

            if (OriginalElements is not null)
            {
                for (var i = 0; i < OriginalElements.Count; i++)
                {
                    if (OriginalElements[i] is not { } elementSnapshot)
                    {
                        continue;
                    }

                    var origEntry = internalEntry.GetComplexCollectionOriginalEntry(Metadata, i);

                    if (origEntry.EntityState == EntityState.Detached)
                    {
                        origEntry.SetEntityState(EntityState.Deleted);
                    }

                    elementSnapshot.RestoreOriginalValues(origEntry);
                }
            }

            // Re-run EF Core's collection change detection against the restored original snapshot so current,
            // modified, added, and deleted element entries reconcile cleanly.
            internalEntry.SetOriginalValue(Metadata, OriginalList, index: -1, skipChangeDetection: false);
        }

        public void RestoreModifiedFlags(InternalEntryBase internalEntry)
        {
            if (IsModified)
            {
                internalEntry.SetPropertyModified(Metadata, isModified: true, recurse: false);
            }

            if (CurrentElements is null || internalEntry[Metadata] is not IList currentList)
            {
                return;
            }

            var count = Math.Min(CurrentElements.Count, currentList.Count);

            for (var i = 0; i < count; i++)
            {
                if (CurrentElements[i] is not { } elementSnapshot || currentList[i] is null)
                {
                    continue;
                }

                var currEntry = internalEntry.GetComplexCollectionEntry(Metadata, i);
                elementSnapshot.RestoreModifiedFlags(currEntry);
            }
        }

        private static void _DetachEntries(IReadOnlyList<InternalComplexEntry?> entries)
        {
            if (entries.Count == 0)
            {
                return;
            }

            // Detaching mutates the backing list slots, so snapshot references before detaching.
            var toDetach = new List<InternalComplexEntry>(entries.Count);

            foreach (var entry in entries)
            {
                if (entry is not null && entry.EntityState != EntityState.Detached)
                {
                    toDetach.Add(entry);
                }
            }

            foreach (var entry in toDetach)
            {
                if (entry.EntityState != EntityState.Detached)
                {
                    entry.SetEntityState(EntityState.Detached);
                }
            }
        }
    }
}
