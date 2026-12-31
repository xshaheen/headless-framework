// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Runtime.CompilerServices;
using Headless.UnitOfWork;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace Headless.AuditLog.Internal;

/// <summary>
/// Counts the audit rows the EF storage adds to a context once the save that writes them commits. A row added to the
/// tracker is written by whichever later save of that context runs, so the count follows the save: one that commits on
/// its own counts at once, one inside a unit of work counts when the unit commits, and one inside a transaction begun
/// outside a unit of work is not counted, because nothing reports that commit.
/// </summary>
internal sealed class EfAuditLogCommittedRows(AuditLogMetrics metrics)
{
    private readonly ConditionalWeakTable<DbContext, ContextRows> _rowsByContext = [];

    /// <summary>Counts <paramref name="row"/> once a save of <paramref name="context"/> writes it and commits.</summary>
    public void Track(DbContext context, AuditLogEntry row)
    {
        if (!metrics.Enabled)
        {
            return;
        }

        _rowsByContext.GetValue(context, static _ => new ContextRows()).Add(row);
        _Subscribe(context);
    }

    /// <summary>Counts <paramref name="rows"/> once a save of <paramref name="context"/> writes them and commits.</summary>
    public void Track(DbContext context, IReadOnlyList<AuditLogEntry> rows)
    {
        if (!metrics.Enabled || rows.Count == 0)
        {
            return;
        }

        _rowsByContext.GetValue(context, static _ => new ContextRows()).AddRange(rows);
        _Subscribe(context);
    }

    /// <summary>
    /// Counts <paramref name="count"/> rows <paramref name="context"/> already wrote in the transaction of
    /// <paramref name="unitOfWork"/> once that unit commits. Tracking the context instead would miss a unit over raw
    /// ADO.NET, which no context is bound to.
    /// </summary>
    public void CountWithUnit(IUnitOfWork unitOfWork, DbContext context, int count)
    {
        if (!metrics.Enabled || context.Database.CurrentTransaction is not { } transaction)
        {
            return;
        }

        try
        {
            metrics.CountWhenCommitted(
                unitOfWork,
                transaction.GetDbTransaction(),
                AuditLogMetrics.StorageEntityFramework,
                count
            );
        }
        catch (InvalidOperationException)
        {
            // The unit is completing or no longer accepts registrations. The rows are written, and a throw here would
            // report the write as failed, so they stay uncounted instead.
        }
    }

    private void _Subscribe(DbContext context)
    {
        // A pooled context drops its event handlers when it returns to the pool, so subscribe per tracking call;
        // removing first keeps a context that is still subscribed from counting a save twice.
        context.SavingChanges -= _OnSavingChanges;
        context.SavingChanges += _OnSavingChanges;
        context.SavedChanges -= _OnSavedChanges;
        context.SavedChanges += _OnSavedChanges;
        context.SaveChangesFailed -= _OnSaveChangesFailed;
        context.SaveChangesFailed += _OnSaveChangesFailed;
    }

    private void _OnSavingChanges(object? sender, SavingChangesEventArgs e)
    {
        if (sender is DbContext context && _rowsByContext.TryGetValue(context, out var rows))
        {
            rows.BeginSave(context);
        }
    }

    private void _OnSaveChangesFailed(object? sender, SaveChangesFailedEventArgs e)
    {
        if (sender is DbContext context && _rowsByContext.TryGetValue(context, out var rows))
        {
            rows.Restore(rows.EndSave());
        }
    }

    private void _OnSavedChanges(object? sender, SavedChangesEventArgs e)
    {
        if (sender is not DbContext context || !_rowsByContext.TryGetValue(context, out var rows))
        {
            return;
        }

        var written = rows.EndSave(context, e.AcceptAllChangesOnSuccess, e.EntitiesSavedCount);

        if (written.Count == 0)
        {
            return;
        }

        var transaction = context.Database.CurrentTransaction;

        if (transaction is null || !context.Database.IsRelational())
        {
            // No transaction outlives the save: EF committed the rows before raising this event.
            metrics.RowsCommitted(AuditLogMetrics.StorageEntityFramework, written.Count);

            return;
        }

        try
        {
            var unit = context.UnitOfWork();

            if (!AuditLogMetrics.Carries(unit, transaction.GetDbTransaction()))
            {
                return;
            }

            unit.OnCompleted(() =>
            {
                metrics.RowsCommitted(AuditLogMetrics.StorageEntityFramework, written.Count);

                return ValueTask.CompletedTask;
            });

            // A failed unit rolled the rows back; a replayed save writes those still tracked again and counts them
            // then.
            unit.OnFailed(_ =>
            {
                rows.Restore(written);

                return ValueTask.CompletedTask;
            });
        }
        catch (InvalidOperationException)
        {
            // The context's unit is completing or no longer accepts registrations. The save itself succeeded, and a
            // throw from this event would report it as failed, so the rows stay uncounted instead.
        }
    }

    /// <summary>The rows added to one context that no committed save has written yet.</summary>
    private sealed class ContextRows
    {
        private readonly Lock _gate = new();
        private List<AuditLogEntry> _pending = [];
        private List<AuditLogEntry> _saving = [];

        public void Add(AuditLogEntry row)
        {
            lock (_gate)
            {
                _pending.Add(row);
            }
        }

        public void AddRange(IReadOnlyList<AuditLogEntry> rows)
        {
            lock (_gate)
            {
                _pending.AddRange(rows);
            }
        }

        public void Restore(List<AuditLogEntry> rows)
        {
            lock (_gate)
            {
                _pending.AddRange(rows);
            }
        }

        /// <summary>
        /// Moves the rows the save is about to insert into the save. A row no longer in the added state was detached
        /// (a discarded capture, a cleared tracker) or already saved, so no save will write it and it is dropped. Rows
        /// still held by an earlier save that reported no outcome, such as one canceled before it ran, are judged again
        /// the same way.
        /// </summary>
        public void BeginSave(DbContext context)
        {
            lock (_gate)
            {
                List<AuditLogEntry> saving = [];

                foreach (var row in _saving.Concat(_pending))
                {
                    if (context.Entry(row).State == EntityState.Added)
                    {
                        saving.Add(row);
                    }
                }

                _saving = saving;
                _pending = [];
            }
        }

        public List<AuditLogEntry> EndSave(
            DbContext? context = null,
            bool acceptAllChangesOnSuccess = true,
            int entitiesSavedCount = 0
        )
        {
            lock (_gate)
            {
                var saved = _saving;
                _saving = [];

                // Explicit audit rows added inside ISaveChangesInterceptor.SavingChanges/SavingChangesAsync arrive
                // after DbContext.SavingChanges already ran, so they sit in _pending. When acceptAllChangesOnSuccess
                // is true, written rows transition to Unchanged; when it is false (as in transactional pipelines that
                // defer AcceptAllChanges until commit), written rows stay Added while EntitiesSavedCount > 0.
                if (context is not null && _pending.Count > 0)
                {
                    List<AuditLogEntry> stillPending = [];

                    foreach (var row in _pending)
                    {
                        var state = context.Entry(row).State;
                        if (
                            state == EntityState.Unchanged
                            || (state == EntityState.Added && !acceptAllChangesOnSuccess && entitiesSavedCount > 0)
                        )
                        {
                            saved.Add(row);
                        }
                        else if (state == EntityState.Added)
                        {
                            stillPending.Add(row);
                        }
                    }

                    _pending = stillPending;
                }

                return saved;
            }
        }
    }
}
