// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;

namespace Headless.Jobs.Infrastructure;

/// <summary>
/// The values an insert was given, so a replayed attempt starts from them. A rolled-back attempt leaves its changes on
/// the caller's instances: a seeded due time, a key the database generated, or what a save interceptor rewrote and
/// would then rewrite a second time.
/// </summary>
internal sealed class JobsInsertIntent
{
    private readonly Dictionary<object, PropertyValues> _values = [with(ReferenceEqualityComparer.Instance)];

    private JobsInsertIntent() { }

    /// <summary>Copies the values of <paramref name="roots" /> and of every entity they reach.</summary>
    /// <remarks>
    /// The entities stay detached, so the copy generates no key and holds no change of its own. An owned entity has no
    /// entry apart from its owner's, so its values are not copied.
    /// </remarks>
    public static JobsInsertIntent Capture(DbContext context, IEnumerable<object> roots)
    {
        var intent = new JobsInsertIntent();
        var pending = new Stack<object>(roots);

        while (pending.TryPop(out var entity))
        {
            if (intent._values.ContainsKey(entity))
            {
                continue;
            }

            var entry = context.Entry(entity);
            intent._values.Add(entity, _Copy(entry.CurrentValues));

            foreach (var navigation in entry.Navigations)
            {
                if (navigation.CurrentValue is not { } target || navigation.Metadata.TargetEntityType.IsOwned())
                {
                    continue;
                }

                if (navigation.Metadata.IsCollection)
                {
                    foreach (var item in (IEnumerable)target)
                    {
                        pending.Push(item);
                    }
                }
                else
                {
                    pending.Push(target);
                }
            }
        }

        return intent;
    }

    /// <summary>Writes the copied values back to the same instances.</summary>
    public void Restore(DbContext context)
    {
        foreach (var (entity, values) in _values)
        {
            // Copied again, because the next attempt may change an array in place too.
            context.Entry(entity).CurrentValues.SetValues(_Copy(values));
        }
    }

    private static PropertyValues _Copy(PropertyValues values)
    {
        var copy = values.Clone();

        foreach (var property in copy.Properties)
        {
            if (copy[property] is Array array)
            {
                copy[property] = array.Clone();
            }
        }

        return copy;
    }
}
