// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.AuditLog;
using Headless.Context;
using Headless.MultiTenancy;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Headless.EntityFramework;

internal sealed class HeadlessAuditPersistence(
    IServiceProvider serviceProvider,
    ILogger<HeadlessAuditPersistence>? logger = null
) : IHeadlessAuditPersistence
{
    private readonly IAuditChangeCapture? _auditCapture = serviceProvider.GetService<IAuditChangeCapture>();
    private readonly IAuditLogStore? _auditStore = serviceProvider.GetService<IAuditLogStore>();
    private readonly ICurrentUser? _currentUser = serviceProvider.GetService<ICurrentUser>();
    private readonly ICurrentTenant? _currentTenant = serviceProvider.GetService<ICurrentTenant>();

    private readonly ICorrelationIdProvider? _correlationIdProvider =
        serviceProvider.GetService<ICorrelationIdProvider>();

    private readonly IAuditClientInfoProvider? _clientInfo = serviceProvider.GetService<IAuditClientInfoProvider>();
    private readonly TimeProvider _timeProvider = serviceProvider.GetService<TimeProvider>() ?? TimeProvider.System;
    private readonly IOptions<AuditLogOptions>? _auditOptions = serviceProvider.GetService<IOptions<AuditLogOptions>>();

    /// <summary>
    /// Captures audit entries from a pre-materialized change-tracker snapshot.
    /// Returns <see langword="null"/> when audit capture is not registered or fails (with
    /// <see cref="CaptureErrorStrategy.Continue"/>). Always rethrows <see cref="OptionsValidationException"/>,
    /// and rethrows all failures when configured for <see cref="CaptureErrorStrategy.Throw"/>.
    /// </summary>
    public IReadOnlyList<AuditLogEntryData>? CaptureEntries(
        IReadOnlyList<EntityEntry> entries,
        HeadlessSaveEntryContext saveContext
    )
    {
        if (_auditCapture is null)
        {
            return null;
        }

        // A save that changes nothing has nothing to capture, so it reads no actor.
        if (!_HasChanges(entries))
        {
            return [];
        }

        var timestamp = _timeProvider.GetUtcNow();

        try
        {
            // The signed-in user, not the stamp actor: a scope that changes who rows are attributed to still records
            // who ran the operation. It is read inside the try so an ICurrentUser that throws is handled by the capture
            // error strategy like any other capture failure.
            var (userId, accountId) = _currentUser is null ? default : saveContext.GetPrincipalIds(_currentUser);

            return _auditCapture.CaptureChanges(
                entries,
                new AuditCaptureContext
                {
                    UserId = userId?.ToString(),
                    AccountId = accountId?.ToString(),
                    TenantId = HeadlessTenantKey.NormalizeTenantId(_currentTenant?.Id),
                    CorrelationId = _correlationIdProvider?.CorrelationId,
                    IpAddress = _clientInfo?.IpAddress,
                    UserAgent = _clientInfo?.UserAgent,
                    Timestamp = timestamp,
                }
            );
        }
        catch (Exception ex) when (ex is not OptionsValidationException)
        {
            // Elevated to Error: capture failure means an audit-tracked entity change is going to be
            // persisted without its audit row. Operators must see this in logs.
            logger?.LogAuditCaptureFailed(ex);

            var strategy = _auditOptions?.Value.CaptureErrorStrategy ?? CaptureErrorStrategy.Continue;

            if (strategy == CaptureErrorStrategy.Throw)
            {
                throw;
            }

            return null;
        }
    }

    private static bool _HasChanges(IReadOnlyList<EntityEntry> entries)
    {
        foreach (var entry in entries)
        {
            if (entry.State is EntityState.Added or EntityState.Modified or EntityState.Deleted)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Cleans up stale audit entries from a prior failed attempt before an execution strategy retry.
    /// </summary>
    public void PrepareForRetry(DbContext context)
    {
        _auditStore?.PrepareForRetry(context);
    }

    public async Task<HeadlessAuditSplit> AddReadyEntriesAsync(
        DbContext context,
        IReadOnlyList<AuditLogEntryData>? entries,
        CancellationToken cancellationToken
    )
    {
        var (ready, deferred) = _Partition(entries);

        if (ready is null)
        {
            return new(default, entries);
        }

        var handles = await _SaveEntriesAsync(context, ready, cancellationToken).ConfigureAwait(false);

        return new(new(RequiresManualAcceptAllChanges: true, handles), deferred);
    }

    public HeadlessAuditSplit AddReadyEntries(DbContext context, IReadOnlyList<AuditLogEntryData>? entries)
    {
        var (ready, deferred) = _Partition(entries);

        if (ready is null)
        {
            return new(default, entries);
        }

        return new(new(RequiresManualAcceptAllChanges: true, _SaveEntries(context, ready)), deferred);
    }

    // Only a store that adds rows to the saving context can run before the entity save; one that writes on its own
    // connection would leave an audit row behind for an entity change that then fails.
    private (List<AuditLogEntryData>? Ready, List<AuditLogEntryData>? Deferred) _Partition(
        IReadOnlyList<AuditLogEntryData>? entries
    )
    {
        if (
            entries is not { Count: > 0 }
            || _auditStore is not { AddsToSavingContext: true }
            || _auditCapture is not IAuditEntityIdResolver resolver
        )
        {
            return (null, null);
        }

        List<AuditLogEntryData>? ready = null;
        List<AuditLogEntryData>? deferred = null;

        foreach (var entry in entries)
        {
            if (resolver.RequiresDeferredResolution(entry))
            {
                (deferred ??= []).Add(entry);
            }
            else
            {
                (ready ??= []).Add(entry);
            }
        }

        return (ready, deferred);
    }

    public async Task<HeadlessAuditSaveResult> ResolveAndPersistAsync(
        DbContext context,
        IReadOnlyList<AuditLogEntryData>? entries,
        Func<bool, CancellationToken, Task<int>> baseSaveChangesAsync,
        CancellationToken cancellationToken
    )
    {
        if (entries is not { Count: > 0 })
        {
            return default;
        }

        _ResolveEntityIds(entries);

        if (_auditStore is not { AddsToSavingContext: true })
        {
            // A store that writes its own rows leaves nothing in the tracker, so the second base save would find no
            // changes: there is nothing to hide from it and no tracker state to put back.
            return new(
                RequiresManualAcceptAllChanges: true,
                await _SaveEntriesAsync(context, entries, cancellationToken).ConfigureAwait(false)
            );
        }

        var previousAutoDetectChanges = context.ChangeTracker.AutoDetectChangesEnabled;
        context.ChangeTracker.AutoDetectChangesEnabled = false;
        var persistedThroughContextSave = false;
        IReadOnlyList<IAuditLogStoreEntry> auditEntries;

        try
        {
            var pendingEntries = PendingEntriesSnapshot.Capture(context);
            auditEntries = await _SaveEntriesAsync(context, entries, cancellationToken).ConfigureAwait(false);

            if (auditEntries.Count > 0)
            {
                pendingEntries.Hide();

                try
                {
                    var savedAuditRows = await baseSaveChangesAsync(false, cancellationToken).ConfigureAwait(false);
                    persistedThroughContextSave = savedAuditRows > 0;
                }
                catch
                {
                    DiscardEntries(new(RequiresManualAcceptAllChanges: true, auditEntries));
                    throw;
                }
                finally
                {
                    pendingEntries.Restore();
                }
            }
        }
        finally
        {
            context.ChangeTracker.AutoDetectChangesEnabled = previousAutoDetectChanges;
        }

        return new(RequiresManualAcceptAllChanges: true, auditEntries, persistedThroughContextSave);
    }

    public HeadlessAuditSaveResult ResolveAndPersist(
        DbContext context,
        IReadOnlyList<AuditLogEntryData>? entries,
        Func<bool, int> baseSaveChanges
    )
    {
        if (entries is not { Count: > 0 })
        {
            return default;
        }

        _ResolveEntityIds(entries);

        if (_auditStore is not { AddsToSavingContext: true })
        {
            // Same rule as the async twin: a store that writes its own rows leaves nothing for a second save.
            return new(RequiresManualAcceptAllChanges: true, _SaveEntries(context, entries));
        }

        var previousAutoDetectChanges = context.ChangeTracker.AutoDetectChangesEnabled;
        context.ChangeTracker.AutoDetectChangesEnabled = false;
        var persistedThroughContextSave = false;
        IReadOnlyList<IAuditLogStoreEntry> auditEntries;

        try
        {
            var pendingEntries = PendingEntriesSnapshot.Capture(context);
            auditEntries = _SaveEntries(context, entries);

            if (auditEntries.Count > 0)
            {
                pendingEntries.Hide();

                try
                {
                    var savedAuditRows = baseSaveChanges(false);
                    persistedThroughContextSave = savedAuditRows > 0;
                }
                catch
                {
                    DiscardEntries(new(RequiresManualAcceptAllChanges: true, auditEntries));
                    throw;
                }
                finally
                {
                    pendingEntries.Restore();
                }
            }
        }
        finally
        {
            context.ChangeTracker.AutoDetectChangesEnabled = previousAutoDetectChanges;
        }

        return new(RequiresManualAcceptAllChanges: true, auditEntries, persistedThroughContextSave);
    }

    public void CompleteSuccessfulSave(
        DbContext context,
        HeadlessAuditSaveResult auditSave,
        bool acceptAllChangesOnSuccess
    )
    {
        if (!auditSave.RequiresManualAcceptAllChanges)
        {
            return;
        }

        // Detach the audit rows before accepting: AcceptAllChanges would otherwise snapshot every JSON column of
        // each row just before the row leaves the tracker.
        ReleaseEntries(auditSave);

        if (acceptAllChangesOnSuccess)
        {
            context.ChangeTracker.AcceptAllChanges();
        }
    }

    public void DiscardEntries(HeadlessAuditSaveResult auditSave)
    {
        if (auditSave.AuditEntries is null)
        {
            return;
        }

        foreach (var entry in auditSave.AuditEntries)
        {
            entry.DiscardPendingChanges();
        }
    }

    public void ReleaseEntries(HeadlessAuditSaveResult auditSave)
    {
        if (auditSave.AuditEntries is null)
        {
            return;
        }

        foreach (var entry in auditSave.AuditEntries)
        {
            entry.ReleaseAfterCommit();
        }
    }

    private void _ResolveEntityIds(IReadOnlyList<AuditLogEntryData> entries)
    {
        if (_auditCapture is IAuditEntityIdResolver resolver)
        {
            resolver.ResolveEntityIds(entries);
        }
    }

    private IReadOnlyList<IAuditLogStoreEntry> _SaveEntries(DbContext context, IReadOnlyList<AuditLogEntryData> entries)
    {
        if (_auditStore is null)
        {
            return [];
        }

        return _auditStore.Save(entries, context)
            ?? throw new InvalidOperationException(
                "IAuditLogStore.Save returned null; implementation must return an empty list when no entries are saved, never null."
            );
    }

    private async Task<IReadOnlyList<IAuditLogStoreEntry>> _SaveEntriesAsync(
        DbContext context,
        IReadOnlyList<AuditLogEntryData> entries,
        CancellationToken cancellationToken
    )
    {
        if (_auditStore is null)
        {
            return [];
        }

        // ReSharper disable once NullCoalescingConditionIsAlwaysNotNullAccordingToAPIContract
        var result = await _auditStore.SaveAsync(entries, context, cancellationToken).ConfigureAwait(false);

        return result
            ?? throw new InvalidOperationException(
                "IAuditLogStore.SaveAsync returned null; implementation must return an empty list when no entries are saved, never null."
            );
    }
}

internal static partial class HeadlessAuditPersistenceLog
{
    [LoggerMessage(
        EventId = 8,
        EventName = "AuditPersistenceCaptureFailed",
        Level = LogLevel.Error,
        Message = "Audit change capture failed."
    )]
    internal static partial void LogAuditCaptureFailed(this ILogger logger, Exception exception);
}
