// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;

namespace Headless.Jobs.Infrastructure;

/// <summary>
/// The values an insert, or an update of whole entities, was given, so a replayed attempt starts from them. A rolled-back attempt leaves its changes on
/// the caller's instances: a seeded due time, a key the database generated, or what a save interceptor rewrote and
/// would then rewrite a second time.
/// </summary>
/// <remarks>
/// It reads and writes through the entries of the context it was captured with, which must stay open while attempts
/// run. An attempt's own context never sees the copy, so a shadow value the caller could not set stays unset there and
/// EF fills it as on a first insert.
/// </remarks>
internal sealed class JobsInsertIntent
{
    private readonly Dictionary<object, (EntityEntry Entry, PropertyValues Values)> _entities =
    [
        with(ReferenceEqualityComparer.Instance),
    ];

    private JobsInsertIntent() { }

    /// <summary>Copies the values of <paramref name="roots" /> and of every entity they reach.</summary>
    /// <remarks>The entities stay detached, so the copy generates no key and holds no change of its own.</remarks>
    public static JobsInsertIntent Capture(DbContext context, IEnumerable<object> roots)
    {
        var intent = new JobsInsertIntent();
        var pending = new Stack<EntityEntry>();

        foreach (var root in roots)
        {
            // A model may leave out an optional table, such as compensation descriptors, and the insert then skips it.
            if (context.Model.FindRuntimeEntityType(root.GetType()) is not null)
            {
                pending.Push(context.Entry(root));
            }
        }

        while (pending.TryPop(out var entry))
        {
            if (!intent._entities.TryAdd(entry.Entity, (entry, _Copy(entry.CurrentValues))))
            {
                continue;
            }

            // Only the navigation knows the entity type of an owned or shared-type target: DbContext.Entry throws on one.
            foreach (var navigation in entry.Navigations)
            {
                if (navigation is ReferenceEntry { TargetEntry: { } target })
                {
                    pending.Push(target);
                }
                else if (navigation is CollectionEntry { CurrentValue: IEnumerable items } collection)
                {
                    foreach (var item in items)
                    {
                        if (collection.FindEntry(item) is { } itemEntry)
                        {
                            pending.Push(itemEntry);
                        }
                    }
                }
            }
        }

        return intent;
    }

    /// <summary>Writes the copied values back to the same instances.</summary>
    public void Restore()
    {
        foreach (var (entry, values) in _entities.Values)
        {
            // Copied again, because the next attempt may change a value in place too.
            entry.CurrentValues.SetValues(_Copy(values));
        }
    }

    private static PropertyValues _Copy(PropertyValues values)
    {
        var copy = values.Clone();

        foreach (var property in copy.Properties)
        {
            var value = copy[property];
            // The default comparer shares an array instead of copying it.
            var snapshot = value is Array array ? array.Clone() : property.GetValueComparer().Snapshot(value);

            if (!ReferenceEquals(snapshot, value))
            {
                copy[property] = snapshot;
            }
        }

        return copy;
    }
}
