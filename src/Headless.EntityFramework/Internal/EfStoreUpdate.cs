// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Domain;
using Microsoft.EntityFrameworkCore;

namespace Headless.EntityFramework.Internal;

/// <summary>Stages updates of records a built-in EF store read without tracking them.</summary>
internal static class EfStoreUpdate
{
    /// <summary>
    /// Stages <paramref name="records" /> as <c>UpdateRange</c> does, with the stored row's values as their original
    /// values.
    /// </summary>
    /// <remarks>
    /// <c>UpdateRange</c> alone takes a detached record's new values as its original ones too, so an audit log would
    /// report them as the values before the change. A record with no stored row is still staged, so the save fails with
    /// <see cref="DbUpdateConcurrencyException" />.
    /// </remarks>
    /// <param name="context">The context that saves the update, inside the transaction that holds the rows' scope.</param>
    /// <param name="records">The records to write; the context must not already track their rows.</param>
    /// <param name="cancellationToken">Cancels the read of the stored rows.</param>
    public static async Task UpdateFromStoredAsync<TEntity>(
        this DbContext context,
        IReadOnlyCollection<TEntity> records,
        CancellationToken cancellationToken
    )
        where TEntity : AggregateRoot<Guid>
    {
        if (records.Count == 0)
        {
            return;
        }

        var set = context.Set<TEntity>();
        var ids = records.Select(x => x.Id).ToArray();
        var stored = await set.AsNoTracking()
            .Where(x => ids.Contains(x.Id))
            .ToDictionaryAsync(x => x.Id, cancellationToken)
            .ConfigureAwait(false);

        set.UpdateRange(records);

        foreach (var record in records)
        {
            if (stored.TryGetValue(record.Id, out var row))
            {
                var entry = context.Entry(record);
                entry.OriginalValues.SetValues(row);

                // Reset UpdatedAt to the stored original so a stale timestamp on a detached record is not treated as an
                // explicit update stamp by HeadlessAuditSaveEntryProcessor, and plain contexts keep the stored timestamp
                // instead of rewinding it backwards.
                if (record is IUpdateAudit)
                {
                    var updatedAt = entry.Property(nameof(IUpdateAudit.UpdatedAt));
                    updatedAt.CurrentValue = updatedAt.OriginalValue;
                    updatedAt.IsModified = false;
                }

                // OriginalValues now holds the stored row from the database, so audit capture can diff against it.
                if (context is IHeadlessDbContextRuntimeOwner owner)
                {
                    owner.Runtime.ForgetUnknownOriginalValues(entry);
                }
            }
        }
    }
}
