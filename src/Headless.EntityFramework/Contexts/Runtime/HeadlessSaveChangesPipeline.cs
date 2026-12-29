// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using Headless.AuditLog;
using Headless.Domain;
using Headless.UnitOfWork;
using Headless.UnitOfWork.Internal;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Headless.EntityFramework;

/// <summary>
/// Default <see cref="IHeadlessSaveChangesPipeline"/> implementation.
/// </summary>
/// <remarks>
/// <para>
/// Terminal-stage ordering: <see cref="HeadlessLocalEventSaveEntryProcessor"/> and
/// <see cref="HeadlessMessageCollectorSaveEntryProcessor"/> run last so consumer processors can mutate
/// entities before message-collection sees the final state.
/// </para>
/// <para>
/// Unit of work: the unit bound to the context by <c>IUnitOfWorkFactory.RunAsync(db, …)</c> or
/// <c>Enlist(db, tx)</c> is the one a caller-owned save enlists in; a pipeline-owned
/// save enlists its own transaction and binds that unit to the context for the save's duration. A context built
/// over the connection of a sibling context that carries a unit adopts that unit before the save, so its save is
/// a caller-owned save inside the sibling's transaction. The unit
/// travels explicitly: the outbox dispatcher receives it as an argument, and a domain-event handler reads it
/// from the context it was handed (<c>db.UnitOfWork()</c>). A save inside a caller-owned transaction that
/// carries integration events requires a unit that owns that transaction; otherwise it fails before any
/// dispatch rather than writing outbox rows non-atomically.
/// </para>
/// <para>
/// Cancellation: <c>transaction.CommitAsync</c> has no implicit timeout beyond the supplied
/// <see cref="CancellationToken"/>. Callers should pass a deadline-bounded token when needed.
/// </para>
/// <para>
/// Design note: <see cref="Microsoft.EntityFrameworkCore.Diagnostics.ISaveChangesInterceptor"/> was
/// considered for this pipeline but rejected. The interceptor model cannot defer
/// <c>AcceptAllChanges</c> (the second <c>SaveChanges(false)</c> call needs deferred accept, controlled
/// by the caller via <c>acceptAllChangesOnSuccess: false</c>), and cannot compose ordered
/// <see cref="IHeadlessSaveEntryProcessor"/> stages with guaranteed terminal-stage placement. The
/// pipeline owns the explicit transaction boundary that interceptors don't expose cleanly.
/// </para>
/// </remarks>
internal sealed class HeadlessSaveChangesPipeline(
    IServiceProvider serviceProvider,
    HeadlessDbContextOptions options,
    IHeadlessAuditPersistence auditPersistence,
    IUnitOfWorkFactory unitOfWorkFactory,
    IDomainEventDispatcher? domainEventDispatcher = null,
    IHeadlessOutboxDispatcher? outboxDispatcher = null,
    ILogger<HeadlessSaveChangesPipeline>? logger = null
) : IHeadlessSaveChangesPipeline
{
    private const string _HandlerReturnedReason =
        "A domain-event handler returned during a SaveChanges that commits its own transaction, and a replay of that save would not run the handler again, so anything it wrote outside the change tracker would be lost. Run the save inside RunAsync so a replay re-runs the handlers, or keep the handler's writes in the change tracker.";

    private const string _DispatchedOccurrencesReason =
        "SaveChanges dispatched domain events inside a RunAsync block and then cleared them, so a replay of the block would commit the entities without re-sending their messages. Raise the events from inside the block that replays, or let the fault reach the caller.";

    private const string _SiblingWriteReason =
        "A second DbContext saved into a unit of work another context's SaveChanges enlisted, most likely from a domain-event handler, and that save replays without re-running the handler. Save the second context inside a RunAsync block that owns the unit.";

    private const string _MissingOutboxDispatcherMessage =
        "Headless EF collected integration events to enqueue, but no IHeadlessOutboxDispatcher is registered. "
        + "Reference the Headless.EntityFramework.Messaging package and call "
        + "AddHeadlessDbContextServices(...).AddIntegrationEventOutbox().";

    // An array, so the per-entry processor loop enumerates without allocating.
    private readonly IHeadlessSaveEntryProcessor[] _entryProcessors = options.ResolveSaveEntryProcessors(
        serviceProvider
    );

    private readonly bool _hasOnlyBuiltInProcessors = options.HasOnlyBuiltInSaveEntryProcessors;

    // Only the built-in dispatcher resolves handlers from DI, so only it can say a payload has none; any other
    // dispatcher may deliver events elsewhere, and every event it would receive is still synthesized and dispatched.
    private readonly Func<Type, bool>? _domainEventHandlerFilter = domainEventDispatcher
        is ServiceProviderDomainEventDispatcher builtIn
        ? builtIn.HasHandler
        : null;

    private static readonly ConditionalWeakTable<IDbContextOptions, StrongBox<bool>> _PostSaveInterceptorCache = [];

    private static readonly ConditionalWeakTable<
        IDbContextOptions,
        StrongBox<bool>
    >.CreateValueCallback _ComputeHasPostSaveInterceptor = static options => new StrongBox<bool>(
        _ComputePostSaveInterceptor(options)
    );

    private readonly ILogger<HeadlessSaveChangesPipeline> _logger = logger
        ?? NullLogger<HeadlessSaveChangesPipeline>.Instance;

    public async Task<int> SaveChangesAsync(
        DbContext context,
        Func<bool, CancellationToken, Task<int>> baseSaveChangesAsync,
        bool acceptAllChangesOnSuccess,
        CancellationToken cancellationToken = default
    )
    {
        _ThrowIfSaveLeavesRawInbox(context);

        // Materialize once — the framework processors don't add new ChangeTracker entries during
        // _ProcessEntries, so a single snapshot is correct for the audit capture too.
        var trackedEntries = _SnapshotEntries(context);
        var saveContext = _ProcessEntries(context, trackedEntries);

        // Adopts the unit a sibling context began over this context's connection, so the save runs inside that
        // unit's transaction instead of beginning a second one on a connection that already has one.
        _ = context.UnitOfWork();

        var hasCurrentTransaction = context.Database.CurrentTransaction is not null;
        var hasHandledDomainEvent = _HasHandledDomainEvent(saveContext);
        var capturesAgainAfterDrain = _CapturesAgainAfterDrain(
            saveContext,
            hasCurrentTransaction,
            hasHandledDomainEvent
        );

        if (!_hasOnlyBuiltInProcessors && !capturesAgainAfterDrain)
        {
            trackedEntries = _FinalizePostProcessorEntries(context, saveContext);
        }

        var auditEntries = capturesAgainAfterDrain
            ? null
            : auditPersistence.CaptureEntries(trackedEntries, saveContext);

        var state = new AsyncSaveState(
            context,
            saveContext,
            new StrongBox<IReadOnlyList<AuditLogEntryData>?>(auditEntries),
            capturesAgainAfterDrain,
            acceptAllChangesOnSuccess,
            baseSaveChangesAsync,
            new StrongBox<bool>(),
            cancellationToken
        );

        if (hasCurrentTransaction)
        {
            _EnsureUnitOfWorkOwnsCallerTransaction(context, saveContext);

            return await _ExecuteWithinCurrentTransactionAsync(state).ConfigureAwait(false);
        }

        if (!_RequiresExplicitTransaction(context, auditEntries, saveContext, hasHandledDomainEvent))
        {
            saveContext.SavedWithoutOriginals = _CollectSavedWithoutOriginals(context, trackedEntries);
            var result = await baseSaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken).ConfigureAwait(false);
            _CompleteSuccessfulSave(context, saveContext, default, acceptAllChangesOnSuccess);

            return result;
        }

        var saved = await context
            .Database.CreateExecutionStrategy()
            .ExecuteAsync(state, _ExecuteWithNewTransactionAsync)
            .ConfigureAwait(false);
        saveContext.NonRetryableFailure?.Throw();
        return saved;
    }

    public int SaveChanges(DbContext context, Func<bool, int> baseSaveChanges, bool acceptAllChangesOnSuccess)
    {
        _ThrowIfSaveLeavesRawInbox(context);

        var trackedEntries = _SnapshotEntries(context);
        var saveContext = _ProcessEntries(context, trackedEntries);

        // Same adoption as the async path.
        _ = context.UnitOfWork();

        var hasCurrentTransaction = context.Database.CurrentTransaction is not null;
        var hasHandledDomainEvent = _HasHandledDomainEvent(saveContext);
        var capturesAgainAfterDrain = _CapturesAgainAfterDrain(
            saveContext,
            hasCurrentTransaction,
            hasHandledDomainEvent
        );

        if (!_hasOnlyBuiltInProcessors && !capturesAgainAfterDrain)
        {
            trackedEntries = _FinalizePostProcessorEntries(context, saveContext);
        }

        var auditEntries = capturesAgainAfterDrain
            ? null
            : auditPersistence.CaptureEntries(trackedEntries, saveContext);

        var state = new SaveState(
            context,
            saveContext,
            new StrongBox<IReadOnlyList<AuditLogEntryData>?>(auditEntries),
            capturesAgainAfterDrain,
            acceptAllChangesOnSuccess,
            baseSaveChanges,
            new StrongBox<bool>()
        );

        if (hasCurrentTransaction)
        {
            _EnsureUnitOfWorkOwnsCallerTransaction(context, saveContext);

            return _ExecuteWithinCurrentTransaction(state);
        }

        if (!_RequiresExplicitTransaction(context, auditEntries, saveContext, hasHandledDomainEvent))
        {
            saveContext.SavedWithoutOriginals = _CollectSavedWithoutOriginals(context, trackedEntries);
            var result = baseSaveChanges(acceptAllChangesOnSuccess);
            _CompleteSuccessfulSave(context, saveContext, default, acceptAllChangesOnSuccess);

            return result;
        }

        var saved = context.Database.CreateExecutionStrategy().Execute(state, _ExecuteWithNewTransaction);
        saveContext.NonRetryableFailure?.Throw();
        return saved;
    }

    // A save with no transaction commits alone, exactly as a RunAsync block does. It is refused before a processor stamps
    // an entity, and with nothing to write too, so the outcome does not depend on what the message changed.
    private static void _ThrowIfSaveLeavesRawInbox(DbContext context)
    {
        if (!RawInboxAttempt.IsRunning)
        {
            return;
        }

        // Adopts a sibling context's unit first, whose transaction this save then runs in.
        _ = context.UnitOfWork();

        if (context.Database.CurrentTransaction is null)
        {
            RawInboxAttempt.ThrowIfRunning();
        }
    }

    // Resolved per recollection pass rather than cached: the pipeline instance is shared by every context in the
    // scope, so a lazily written cache would need synchronization, and the chain is a handful of processors.
    private HeadlessMessageCollectorSaveEntryProcessor? _ResolveMessageCollector()
    {
        return _entryProcessors.OfType<HeadlessMessageCollectorSaveEntryProcessor>().SingleOrDefault();
    }

    private static EntityEntry[] _SnapshotEntries(DbContext context)
    {
        // Single allocation, single ChangeTracker traversal — feeds both _ProcessEntries and the
        // initial audit capture.
        EntityEntry[] entries = [.. context.ChangeTracker.Entries()];

        foreach (var entry in entries)
        {
            if (entry.State is EntityState.Added or EntityState.Modified or EntityState.Deleted)
            {
                _DropGeneratedValues(entry);
            }
        }

        return entries;
    }

    // A save that was not accepted, because the caller waits for its own commit, leaves its generated keys and computed
    // values on the entries. EF Core drops them when it saves again, but the processors and the audit capture read the
    // entries before that, and would take the key of a rolled-back save for the final one.
    private static void _DropGeneratedValues(EntityEntry entry)
    {
#pragma warning disable EF1001 // EF Core has no public way to drop the values an earlier save generated.
        entry.GetInfrastructure().DiscardStoreGeneratedValues();
#pragma warning restore EF1001
    }

    // The save's own exception is the caller's outcome; a fault while rolling the unit back (its failure drain
    // disposing scope-local state) is logged so it can never replace the failure that caused the rollback.
    private async ValueTask _RollBackQuietlyAsync(IUnitOfWork unitOfWork)
    {
        try
        {
            await unitOfWork.RollbackAsync().ConfigureAwait(false);
        }
        catch (Exception rollbackFault)
        {
            _logger.LogUnitOfWorkRollbackFailed(rollbackFault);
        }
    }

    // Integration events are the writes that must land inside the caller's transaction (outbox rows); a save
    // without them under a caller-owned transaction is ordinary EF usage and needs no unit of work. Handlers can
    // still add integration events during the drain — the outbox dispatcher repeats this check at dispatch time.
    private static void _EnsureUnitOfWorkOwnsCallerTransaction(DbContext context, HeadlessSaveEntryContext saveContext)
    {
        if (saveContext.IntegrationEventEmitters.Count == 0)
        {
            return;
        }

        // CurrentTransaction was verified non-null by the caller; null-forgiving here documents that.
        var currentTransaction = context.Database.CurrentTransaction!.GetDbTransaction();

        if (
            context.UnitOfWork()?.Resource is IRelationalUnitOfWorkResource resource
            && ReferenceEquals(resource.Transaction, currentTransaction)
        )
        {
            return;
        }

        throw new InvalidOperationException(HeadlessUnitOfWorkMessages.CallerOwnedTransactionWithoutUnitOfWork);
    }

    private HeadlessSaveEntryContext _ProcessEntries(DbContext context, IReadOnlyList<EntityEntry> entries)
    {
        var tenantId = context is IHeadlessDbContext headlessContext
            ? HeadlessTenantKey.NormalizeTenantId(headlessContext.TenantId)
            : null;
        var saveContext = new HeadlessSaveEntryContext(context, tenantId)
        {
            TrackedEntries = entries,
            DomainEventHandlerFilter = _domainEventHandlerFilter,
        };

        foreach (var entry in entries)
        {
            foreach (var processor in _entryProcessors)
            {
                processor.Process(entry, saveContext);
            }
        }

        return saveContext;
    }

    private Task<int> _ExecuteWithinCurrentTransactionAsync(AsyncSaveState state)
    {
        // CurrentTransaction was just verified non-null above; null-forgiving here documents that.
        var currentTransaction = state.Context.Database.CurrentTransaction!;
        return _SaveWithinTransactionAsync(
            state,
            currentTransaction,
            state.Context.UnitOfWork(),
            commitTransaction: false
        );
    }

    private int _ExecuteWithinCurrentTransaction(SaveState state)
    {
        // CurrentTransaction was just verified non-null above; null-forgiving here documents that.
        var currentTransaction = state.Context.Database.CurrentTransaction!;
        return _SaveWithinTransaction(state, currentTransaction, state.Context.UnitOfWork(), commitTransaction: false);
    }

    private async Task<int> _ExecuteWithNewTransactionAsync(AsyncSaveState state)
    {
        var retryPrevented = false;
        int? saved = null;

        try
        {
            await using var transaction = await state
                .Context.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, state.CancellationToken)
                .ConfigureAwait(false);

            // Observed mode: the pipeline commits, the unit only makes the transaction visible to everything
            // invoked inside the save — the outbox dispatcher receives it, handlers read it from the context —
            // and drains their after-commit registrations once the commit is durable.
            await using var unitOfWork = unitOfWorkFactory.Enlist(state.Context, transaction);
            try
            {
                saved = await _SaveWithinTransactionAsync(state, transaction, unitOfWork, commitTransaction: true)
                    .ConfigureAwait(false);
            }
            catch (Exception fault) when (!state.SaveContext.CommitStarted)
            {
                // The transaction rolls back when it is disposed below; tell the unit so participants observe a
                // rollback (not an abandon), and read the retry marker before the unit reaches its terminal state.
                retryPrevented = _MustNotReplay(unitOfWork, fault);
                await _RollBackQuietlyAsync(unitOfWork).ConfigureAwait(false);

                throw;
            }

            try
            {
                await unitOfWork.CompleteAsync(state.CancellationToken).ConfigureAwait(false);
            }
            catch (Exception drainFault) when (unitOfWork.State == UnitOfWorkState.Completed)
            {
                // The commit is durable; only an after-commit callback faulted.
                // Throwing would report a failed save for committed rows and invite a retry that applies them twice,
                // so the fault is logged, as RunAsync does for the same drain fault.
                _logger.LogPostCommitDrainFaulted(drainFault);
            }

            return saved.Value;
        }
        catch (Exception exception) when (saved.HasValue)
        {
            _logger.LogPostCommitCleanupFaulted(exception);
            return saved.GetValueOrDefault();
        }
        catch (Exception exception) when (state.SaveContext.CommitStarted || retryPrevented)
        {
            // Commit outcomes may be unknown, and writes enlisted in the unit are absent from the retained tracker.
            // A command that ran past its timeout would only hold the caller for that long again.
            // Rethrow outside the execution strategy so it cannot replay an incomplete unit of work.
            state.SaveContext.NonRetryableFailure ??= ExceptionDispatchInfo.Capture(exception);
            return 0;
        }
    }

    private int _ExecuteWithNewTransaction(SaveState state)
    {
        var retryPrevented = false;
        int? saved = null;

        try
        {
            // Sync twin of _ExecuteWithNewTransactionAsync — same open-then-enlist-then-complete shape.
            using var transaction = state.Context.Database.BeginTransaction(IsolationLevel.ReadCommitted);
            using var unitOfWork = unitOfWorkFactory.Enlist(state.Context, transaction);
            try
            {
                saved = _SaveWithinTransaction(state, transaction, unitOfWork, commitTransaction: true);
            }
            catch (Exception fault) when (!state.SaveContext.CommitStarted)
            {
                retryPrevented = _MustNotReplay(unitOfWork, fault);
                _RunBlocking(() => _RollBackQuietlyAsync(unitOfWork));

                throw;
            }

            try
            {
                _RunBlocking(() => unitOfWork.CompleteAsync(CancellationToken.None));
            }
            catch (Exception drainFault) when (unitOfWork.State == UnitOfWorkState.Completed)
            {
                // Same rule as the async twin: the commit is durable, so a callback fault is logged, not thrown.
                _logger.LogPostCommitDrainFaulted(drainFault);
            }

            return saved.Value;
        }
        catch (Exception exception) when (saved.HasValue)
        {
            _logger.LogPostCommitCleanupFaulted(exception);
            return saved.GetValueOrDefault();
        }
        catch (Exception exception) when (state.SaveContext.CommitStarted || retryPrevented)
        {
            // Commit outcomes may be unknown, and writes enlisted in the unit are absent from the retained tracker.
            // A command that ran past its timeout would only hold the caller for that long again.
            // Rethrow outside the execution strategy so it cannot replay an incomplete unit of work.
            state.SaveContext.NonRetryableFailure ??= ExceptionDispatchInfo.Capture(exception);
            return 0;
        }
    }

    // Intentional sync/async twin of _SaveWithinTransaction below: identical save policy (completed-drain
    // domain-event loop, integration flatten+dispatch, audit capture, missing-dispatcher guards). The two
    // are kept in lockstep by hand rather than extracted — any change here must be mirrored in the sync twin.
    private async Task<int> _SaveWithinTransactionAsync(
        AsyncSaveState state,
        IDbContextTransaction transaction,
        IUnitOfWork? unitOfWork,
        bool commitTransaction
    )
    {
        if (commitTransaction)
        {
            auditPersistence.PrepareForRetry(state.Context);
        }

        HeadlessAuditSaveResult auditSave = default;

        try
        {
            // A completed drain is retained across persistence retries. A replay reaches this point only when no handler
            // returned (see _EndReplayAfterHandler), so the retained drain holds nothing a replay would need to redo.
            if (!state.DomainEventsPublished.Value)
            {
                while (_TryTakeDomainOccurrence(state.Context, state.SaveContext) is { } occurrence)
                {
                    state.CancellationToken.ThrowIfCancellationRequested();
                    var dispatcher = _RequireDispatcher(occurrence);
                    if (_MarkHandledOccurrence(state.SaveContext, occurrence))
                    {
                        await dispatcher.DispatchAsync(occurrence, state.CancellationToken).ConfigureAwait(false);
                        _SettleAfterHandler(unitOfWork, commitTransaction);
                    }

                    state.SaveContext.DomainEventCursor++;
                }

                _RecaptureAuditEntries(
                    state.Context,
                    state.SaveContext,
                    state.AuditEntries,
                    state.CapturesAgainAfterDrain
                );
                state.DomainEventsPublished.Value = true;
            }

            // Audit rows that are complete as captured join the entity save as one batch; the rest wait for
            // store-generated keys. Assigned before the save so a failure discards the rows already added.
            var split = await auditPersistence
                .AddReadyEntriesAsync(state.Context, state.AuditEntries.Value, state.CancellationToken)
                .ConfigureAwait(false);
            auditSave = split.Added;

            state.SaveContext.SavedWithoutOriginals = _CollectSavedWithoutOriginals(
                state.Context,
                state.SaveContext.TrackedEntries
            );

            var deferAcceptAllChanges = commitTransaction || _HasAuditEntries(state.AuditEntries.Value);
            var rawSaved = await state
                .BaseSaveChangesAsync(
                    !deferAcceptAllChanges && state.AcceptAllChangesOnSuccess,
                    state.CancellationToken
                )
                .ConfigureAwait(false);

            // A successful SQL write on this transaction proves PostgreSQL has not aborted it unless a post-save
            // interceptor or later user-extensible step could still run SQL before commit.
            var hasPostSaveInterceptor = commitTransaction && _HasPostSaveInterceptor(state.Context);
            var sqlSucceededSinceLastUserCode = rawSaved > 0 && !hasPostSaveInterceptor;

            // The audit rows are not the caller's changes, so they stay out of the returned count.
            var result = Math.Max(0, rawSaved - split.Added.Count);

            if (split.Deferred is { Count: > 0 })
            {
                var deferredAuditSave = await auditPersistence
                    .ResolveAndPersistAsync(
                        state.Context,
                        split.Deferred,
                        state.BaseSaveChangesAsync,
                        state.CancellationToken
                    )
                    .ConfigureAwait(false);
                auditSave = auditSave.Merge(deferredAuditSave);
                sqlSucceededSinceLastUserCode =
                    deferredAuditSave.PersistedThroughContextSave && !hasPostSaveInterceptor;
            }

            if (state.SaveContext.IntegrationEventEmitters.Count > 0)
            {
                var dispatcher = outboxDispatcher
                    ?? throw new InvalidOperationException(_MissingOutboxDispatcherMessage);

                var integrationEvents = state
                    .SaveContext.IntegrationEventEmitters.SelectMany(static emitter => emitter.Events)
                    .DistinctBy(static occurrence => occurrence.EventId, StringComparer.Ordinal)
                    .ToArray();

                // Handlers can add integration events during the drain, so a caller-owned save that started with
                // none is re-checked here: with no unit owning the transaction the events would ship non-atomically.
                var owner = unitOfWork
                    ?? throw new InvalidOperationException(
                        HeadlessUnitOfWorkMessages.CallerOwnedTransactionWithoutUnitOfWork
                    );

                await dispatcher.DispatchAsync(owner, integrationEvents, state.CancellationToken).ConfigureAwait(false);
                sqlSucceededSinceLastUserCode = false;
            }

            if (commitTransaction)
            {
                _ThrowIfRollbackOnly(unitOfWork);
                var providerTransaction = transaction.GetDbTransaction();

                if (!sqlSucceededSinceLastUserCode)
                {
                    await PostgreSqlCommitHealthCheck
                        .VerifyAsync(providerTransaction, state.CancellationToken)
                        .ConfigureAwait(false);
                }

                state.SaveContext.CommitStarted = true;
                var cancelledBeforeCommit = state.CancellationToken.IsCancellationRequested;

                try
                {
                    await transaction.CommitAsync(state.CancellationToken).ConfigureAwait(false);
                }
                catch (Exception commitFault)
                {
                    // The pipeline commits its observed unit's transaction itself, so it reports the outcome the way
                    // an owned unit's CompleteAsync does: the unit fails as in-doubt or faulted, not abandoned, and a
                    // commit that may have landed surfaces as UnitOfWorkInDoubtException.
                    var cancelledDuringCommit =
                        !cancelledBeforeCommit && state.CancellationToken.IsCancellationRequested;
                    var classified = EfUnitOfWorkResource.ClassifyCommitFault(
                        providerTransaction,
                        commitFault,
                        cancelledBeforeCommit,
                        cancelledDuringCommit: cancelledDuringCommit
                    );
                    var reported = await ObservedCommits
                        .FailAsync(unitOfWork!, classified, cancelledBeforeCommit, cancelledDuringCommit)
                        .ConfigureAwait(false);
                    state.SaveContext.NonRetryableFailure = ExceptionDispatchInfo.Capture(reported);

                    if (ReferenceEquals(reported, commitFault))
                    {
                        throw;
                    }

                    throw reported;
                }

                _CompleteCommittedSave(state.Context, state.SaveContext, auditSave, state.AcceptAllChangesOnSuccess);
                return result;
            }

            if (_DispatchedOccurrences(state.SaveContext))
            {
                // A caller-owned save is replayed by the caller's block, not by this pipeline, and the clear below
                // leaves that replay nothing to dispatch: the handlers' and the integration bridge's enlisted rows
                // roll back with the attempt while the emitters stay empty, so the replayed block would commit the
                // aggregate without its messages. End replay while the rows are still atomic with the save.
                unitOfWork?.PreventRetry(_DispatchedOccurrencesReason);
            }
            else if (_WroteIntoObservedUnitThroughSibling(state.Context, unitOfWork, result))
            {
                // This context joined a unit another context's pipeline save enlisted, most likely from one of that
                // save's domain-event handlers. The owning pipeline replays its own save without re-running those
                // handlers, so the rows written here would roll back with the attempt and never be restored.
                unitOfWork!.PreventRetry(_SiblingWriteReason);
            }

            _CompleteSuccessfulSave(state.Context, state.SaveContext, auditSave, state.AcceptAllChangesOnSuccess);

            return result;
        }
        catch (Exception caught)
        {
            try
            {
                auditPersistence.DiscardEntries(auditSave);
            }
            catch (Exception discardFailure)
            {
                _logger.LogAuditDiscardFailed(discardFailure);
            }

            ExceptionDispatchInfo.Capture(caught).Throw();
            throw; // unreachable; satisfies analyzers
        }
    }

    // Intentional sync/async twin of _SaveWithinTransactionAsync above: identical save policy (completed-drain
    // domain-event loop, integration flatten+dispatch, audit capture, missing-dispatcher guards). The two
    // are kept in lockstep by hand rather than extracted — any change here must be mirrored in the async twin.
    private int _SaveWithinTransaction(
        SaveState state,
        IDbContextTransaction transaction,
        IUnitOfWork? unitOfWork,
        bool commitTransaction
    )
    {
        if (commitTransaction)
        {
            auditPersistence.PrepareForRetry(state.Context);
        }

        HeadlessAuditSaveResult auditSave = default;

        try
        {
            if (!state.DomainEventsPublished.Value)
            {
                while (_TryTakeDomainOccurrence(state.Context, state.SaveContext) is { } occurrence)
                {
                    var dispatcher = _RequireDispatcher(occurrence);
                    if (_MarkHandledOccurrence(state.SaveContext, occurrence))
                    {
                        _RunBlocking(() => dispatcher.DispatchAsync(occurrence));
                        _SettleAfterHandler(unitOfWork, commitTransaction);
                    }

                    state.SaveContext.DomainEventCursor++;
                }

                _RecaptureAuditEntries(
                    state.Context,
                    state.SaveContext,
                    state.AuditEntries,
                    state.CapturesAgainAfterDrain
                );
                state.DomainEventsPublished.Value = true;
            }

            // Same split as the async twin: complete audit rows join the entity save, the rest wait for generated keys.
            var split = auditPersistence.AddReadyEntries(state.Context, state.AuditEntries.Value);
            auditSave = split.Added;

            state.SaveContext.SavedWithoutOriginals = _CollectSavedWithoutOriginals(
                state.Context,
                state.SaveContext.TrackedEntries
            );

            var deferAcceptAllChanges = commitTransaction || _HasAuditEntries(state.AuditEntries.Value);
            var rawSaved = state.BaseSaveChanges(!deferAcceptAllChanges && state.AcceptAllChangesOnSuccess);
            var hasPostSaveInterceptor = commitTransaction && _HasPostSaveInterceptor(state.Context);
            var sqlSucceededSinceLastUserCode = rawSaved > 0 && !hasPostSaveInterceptor;
            var result = Math.Max(0, rawSaved - split.Added.Count);

            if (split.Deferred is { Count: > 0 })
            {
                var deferredAuditSave = auditPersistence.ResolveAndPersist(
                    state.Context,
                    split.Deferred,
                    state.BaseSaveChanges
                );
                auditSave = auditSave.Merge(deferredAuditSave);
                sqlSucceededSinceLastUserCode =
                    deferredAuditSave.PersistedThroughContextSave && !hasPostSaveInterceptor;
            }

            if (state.SaveContext.IntegrationEventEmitters.Count > 0)
            {
                var dispatcher = outboxDispatcher
                    ?? throw new InvalidOperationException(_MissingOutboxDispatcherMessage);

                var integrationEvents = state
                    .SaveContext.IntegrationEventEmitters.SelectMany(static emitter => emitter.Events)
                    .DistinctBy(static occurrence => occurrence.EventId, StringComparer.Ordinal)
                    .ToArray();

                var owner = unitOfWork
                    ?? throw new InvalidOperationException(
                        HeadlessUnitOfWorkMessages.CallerOwnedTransactionWithoutUnitOfWork
                    );

                dispatcher.Dispatch(owner, integrationEvents);
                sqlSucceededSinceLastUserCode = false;
            }

            if (commitTransaction)
            {
                _ThrowIfRollbackOnly(unitOfWork);
                var providerTransaction = transaction.GetDbTransaction();

                if (!sqlSucceededSinceLastUserCode)
                {
                    PostgreSqlCommitHealthCheck.Verify(providerTransaction);
                }

                state.SaveContext.CommitStarted = true;

                try
                {
                    transaction.Commit();
                }
                catch (Exception commitFault)
                {
                    // Same report as the async twin; a synchronous commit takes no token, so none was cancelled.
                    var classified = EfUnitOfWorkResource.ClassifyCommitFault(
                        providerTransaction,
                        commitFault,
                        cancelledBeforeCommit: false
                    );
                    var reported = _RunBlocking(() =>
                        ObservedCommits.FailAsync(unitOfWork!, classified, cancelledBeforeCommit: false)
                    );
                    state.SaveContext.NonRetryableFailure = ExceptionDispatchInfo.Capture(reported);

                    if (ReferenceEquals(reported, commitFault))
                    {
                        throw;
                    }

                    throw reported;
                }

                _CompleteCommittedSave(state.Context, state.SaveContext, auditSave, state.AcceptAllChangesOnSuccess);
                return result;
            }

            if (_DispatchedOccurrences(state.SaveContext))
            {
                // Same rule as the async twin: the caller's block replays this save, and the clear below leaves
                // it nothing to dispatch, so end replay while the enlisted rows are still atomic with the save.
                unitOfWork?.PreventRetry(_DispatchedOccurrencesReason);
            }
            else if (_WroteIntoObservedUnitThroughSibling(state.Context, unitOfWork, result))
            {
                // Same rule as the async twin: the owning pipeline replays without re-running the handler that
                // saved through this sibling, so its rows would be lost with the rolled-back attempt.
                unitOfWork!.PreventRetry(_SiblingWriteReason);
            }

            _CompleteSuccessfulSave(state.Context, state.SaveContext, auditSave, state.AcceptAllChangesOnSuccess);

            return result;
        }
        catch (Exception caught)
        {
            try
            {
                auditPersistence.DiscardEntries(auditSave);
            }
            catch (Exception discardFailure)
            {
                _logger.LogAuditDiscardFailed(discardFailure);
            }

            ExceptionDispatchInfo.Capture(caught).Throw();
            throw; // unreachable; satisfies analyzers
        }
    }

    /// <summary>
    /// Ends replay of a pipeline-owned save once a domain-event handler has returned. The execution strategy replays
    /// only the save, resuming the drain after the last handler that returned, so it never runs that handler again:
    /// whatever the handler wrote outside the change tracker (a command on the context's connection, a raw-ADO block
    /// joined through that connection, a transaction-scoped lock) rolls back with the failed attempt and nothing writes
    /// it again, while the aggregate still commits. The pipeline cannot see what a handler wrote, so any handler that
    /// returned ends replay. A handler that throws has not returned, so a transient fault inside it still replays and
    /// re-runs it. A caller-owned save is replayed by the caller's block, which re-runs the handlers.
    /// <para>
    /// A handler that left the unit rollback-only ends the save here. The joined block's entities are still tracked, so
    /// going on would write them, and a constraint they break would hide the block's error; it would also run the
    /// remaining handlers on a unit that cannot commit.
    /// </para>
    /// </summary>
    private static void _SettleAfterHandler(IUnitOfWork? unitOfWork, bool commitTransaction)
    {
        if (commitTransaction)
        {
            unitOfWork?.PreventRetry(_HandlerReturnedReason);
            _ThrowIfRollbackOnly(unitOfWork);
        }
    }

    // A failed joined block is the save's answer, not a fault to retry; a timed-out command would only hold the caller
    // for that long again.
    private static bool _MustNotReplay(IUnitOfWork unitOfWork, Exception fault)
    {
        return unitOfWork.IsRetryPrevented
            || fault is UnitOfWorkRollbackOnlyException
            || CommandTimeoutFaults.IsDriverTimeout(fault);
    }

    /// <summary>
    /// Refuses the pipeline's own commit when a block that joined the save's unit, most likely through a domain-event
    /// handler, returned a failed result. The pipeline commits the transaction itself, so the unit's
    /// <see cref="IUnitOfWork.CompleteAsync"/> would report the failure only after the commit. A save inside a
    /// caller-owned transaction leaves the check to the owner of that transaction.
    /// </summary>
    private static void _ThrowIfRollbackOnly(IUnitOfWork? unitOfWork)
    {
        if (unitOfWork?.RollbackOnlyError is { } error)
        {
            throw new UnitOfWorkRollbackOnlyException(error);
        }
    }

    private IDomainEventDispatcher _RequireDispatcher(EventContext<object> occurrence)
    {
        // Lifecycle events can come from framework records even when the application raises no events of its own.
        return domainEventDispatcher
            ?? throw new InvalidOperationException(
                $"Headless EF collected '{occurrence.Payload.GetType().GetFriendlyTypeName()}', but no IDomainEventDispatcher is registered. "
                    + "Call services.AddHeadlessDbContextServices().AddDomainEvents() or services.AddHeadlessDomainEventDispatcher()."
            );
    }

    /// <summary>
    /// Records that a handler is about to run for <paramref name="occurrence"/>, or reports that none is registered:
    /// an occurrence nobody handles is skipped, and it cannot change the graph.
    /// </summary>
    private static bool _MarkHandledOccurrence(HeadlessSaveEntryContext saveContext, EventContext<object> occurrence)
    {
        if (!saveContext.HasDomainEventHandler(occurrence.Payload.GetType()))
        {
            return false;
        }

        // Snapshot each entry's already-processed mutating state before the first handler can mutate it in place
        // (for example via Remove or State assignment), so recollection detects state transitions accurately.
        saveContext.ProcessedEntityStates ??= _CollectProcessedStates(saveContext.TrackedEntries);
        saveContext.HandlerMayHaveChangedGraph = true;
        saveContext.GraphChangedSinceSnapshot = true;

        return true;
    }

    private EntityEntry[] _FinalizePostProcessorEntries(DbContext context, HeadlessSaveEntryContext saveContext)
    {
        var entries = _SnapshotEntries(context);
        saveContext.TrackedEntries = entries;

        foreach (var entry in entries)
        {
            HeadlessLocalizedSearchSync.SyncEntry(entry);
        }

        _ValidateFinalTenantWrites(saveContext, entries);
        return entries;
    }

    /// <summary>
    /// Validates and recaptures tracked entries when handlers or deferred post-processor saves require it.
    /// </summary>
    /// <remarks>
    /// With only the built-in processors, every framework write goes through the change tracker, so the entries
    /// captured before the drain are still exact unless a handler ran; after one ran, the drain's last recollection
    /// already took the snapshot to capture from. With a custom processor, direct and self-opened saves without
    /// handled domain events already finalized and captured after <see cref="_ProcessEntries"/>; transactional saves
    /// that deferred capture run the same finalization here.
    /// </remarks>
    private void _RecaptureAuditEntries(
        DbContext context,
        HeadlessSaveEntryContext saveContext,
        StrongBox<IReadOnlyList<AuditLogEntryData>?> auditEntries,
        bool captureAfterDrain
    )
    {
        if (!saveContext.HandlerMayHaveChangedGraph && !captureAfterDrain)
        {
            return;
        }

        var entries =
            _hasOnlyBuiltInProcessors && saveContext.TrackedEntries is { } tracked
                ? tracked
                : _SnapshotEntries(context);
        saveContext.TrackedEntries = entries;

        foreach (var entry in entries)
        {
            HeadlessLocalizedSearchSync.SyncEntry(entry);
        }

        _ValidateFinalTenantWrites(saveContext, entries);
        auditEntries.Value = auditPersistence.CaptureEntries(entries, saveContext);
    }

    private void _ValidateFinalTenantWrites(HeadlessSaveEntryContext saveContext, IReadOnlyList<EntityEntry> entries)
    {
        // Handlers and custom processors can change entries after the first pass validates them. Recheck ownership
        // without rerunning lifecycle processors that may emit events or overwrite stamps.
        foreach (var processor in _entryProcessors)
        {
            if (processor is HeadlessEntitySaveEntryProcessor tenantGuard)
            {
                tenantGuard.ValidateFinalWrites(saveContext, entries);
            }
        }
    }

    private static Dictionary<object, ProcessedEntryStates> _CollectProcessedStates(IReadOnlyList<EntityEntry>? entries)
    {
        var states = new Dictionary<object, ProcessedEntryStates>(ReferenceEqualityComparer.Instance);

        if (entries is not null)
        {
            foreach (var entry in entries)
            {
                if (_ToProcessedStateFlag(entry.State) is var flag and not ProcessedEntryStates.None)
                {
                    states[entry.Entity] = flag;
                }
            }
        }

        return states;
    }

    private static ProcessedEntryStates _ToProcessedStateFlag(EntityState state) =>
        state switch
        {
            EntityState.Added => ProcessedEntryStates.Added,
            EntityState.Modified => ProcessedEntryStates.Modified,
            EntityState.Deleted => ProcessedEntryStates.Deleted,
            _ => ProcessedEntryStates.None,
        };

    private static bool _TryMarkProcessedState(Dictionary<object, ProcessedEntryStates> processed, EntityEntry entry)
    {
        var flag = _ToProcessedStateFlag(entry.State);

        if (flag == ProcessedEntryStates.None)
        {
            return false;
        }

        ref var seen = ref CollectionsMarshal.GetValueRefOrAddDefault(processed, entry.Entity, out _);

        if ((seen & flag) != ProcessedEntryStates.None)
        {
            return false;
        }

        seen |= flag;
        return true;
    }

    // The finite budget also covers lifecycle events and new emitters, so recursive handlers fail before saving.
    private const int _MaximumDomainOccurrencesPerSave = 1024;

    private EventContext<object>? _TryTakeDomainOccurrence(DbContext context, HeadlessSaveEntryContext saveContext)
    {
        // Recollect after each completed pass, running the full processor chain for new entities and for already-tracked
        // entities that transitioned into a mutating state not yet processed in this save. Only a handler can change
        // the graph, so the last snapshot stays current until one has run: a save with no occurrences, or whose
        // occurrences have no handlers, skips a full tracker traversal.
        if (
            saveContext.DomainEventCursor == saveContext.PendingDomainEvents.Count
            && saveContext.GraphChangedSinceSnapshot
        )
        {
            var collector = _ResolveMessageCollector();
            saveContext.GraphChangedSinceSnapshot = false;
            var processed = saveContext.ProcessedEntityStates ??= _CollectProcessedStates(saveContext.TrackedEntries);
            var snapshot = _SnapshotEntries(context);
            saveContext.TrackedEntries = snapshot;
            foreach (var entry in snapshot)
            {
                if (_TryMarkProcessedState(processed, entry))
                {
                    foreach (var processor in _entryProcessors)
                    {
                        processor.Process(entry, saveContext);
                    }
                }
                else
                {
                    if (entry.State == EntityState.Modified)
                    {
                        // A handler can soft-delete, restore, or add a domain change to an already-Modified entry
                        // without changing its EntityState; re-run only the idempotent audit and lifecycle processors,
                        // leaving HeadlessEntitySaveEntryProcessor out so ConcurrencyStamp rotates once.
                        foreach (var processor in _entryProcessors)
                        {
                            if (processor is HeadlessAuditSaveEntryProcessor or HeadlessLocalEventSaveEntryProcessor)
                            {
                                processor.Process(entry, saveContext);
                            }
                        }
                    }

                    collector?.Process(entry, saveContext);
                }
            }
        }

        if (saveContext.DomainEventCursor == saveContext.PendingDomainEvents.Count)
        {
            return null;
        }

        if (saveContext.DomainEventCursor >= _MaximumDomainOccurrencesPerSave)
        {
            throw new InvalidOperationException(
                $"Domain event drain exceeded {_MaximumDomainOccurrencesPerSave} occurrences in one save; check for recursive emissions."
            );
        }

        return saveContext.PendingDomainEvents[saveContext.DomainEventCursor];
    }

    // An async continuation must not target the context or scheduler the synchronous save is blocking.
    // The default scheduler can run continuations on any thread, so keep that common path inline.
    private static T _RunBlocking<T>(Func<ValueTask<T>> operation)
    {
        if (SynchronizationContext.Current is not null || TaskScheduler.Current != TaskScheduler.Default)
        {
            return Task.Run(() => operation().AsTask()).GetAwaiter().GetResult();
        }

        var pending = operation();
        return pending.IsCompletedSuccessfully ? pending.Result : pending.AsTask().GetAwaiter().GetResult();
    }

    private static void _RunBlocking(Func<ValueTask> operation)
    {
        if (SynchronizationContext.Current is not null || TaskScheduler.Current != TaskScheduler.Default)
        {
            Task.Run(() => operation().AsTask()).GetAwaiter().GetResult();
            return;
        }

        var pending = operation();
        if (pending.IsCompletedSuccessfully)
        {
            pending.GetAwaiter().GetResult();
            return;
        }

        pending.AsTask().GetAwaiter().GetResult();
    }

    private static bool _RequiresExplicitTransaction(
        DbContext context,
        IReadOnlyList<AuditLogEntryData>? auditEntries,
        HeadlessSaveEntryContext saveContext,
        bool hasHandledDomainEvent
    )
    {
        return _HasAuditEntries(auditEntries)
            || saveContext.IntegrationEventEmitters.Count > 0
            || hasHandledDomainEvent
            || context is IHeadlessDbContextRuntimeOwner { Runtime.RequiresSaveTransaction: true };
    }

    /// <summary>
    /// Whether the save is certain to reach the transactional path and replace the audit entries there, so a capture
    /// taken now would be discarded unread.
    /// </summary>
    /// <remarks>
    /// A handled domain event forces a transaction, and dispatching it makes <see cref="_RecaptureAuditEntries"/>
    /// capture again. A consumer processor makes it capture again on every transactional save, which a caller-owned
    /// transaction or a pending integration event guarantees. Otherwise the first capture is either kept or decides
    /// whether the save needs a transaction at all.
    /// </remarks>
    private bool _CapturesAgainAfterDrain(
        HeadlessSaveEntryContext saveContext,
        bool hasCurrentTransaction,
        bool hasHandledDomainEvent
    )
    {
        return hasHandledDomainEvent
            || (
                !_hasOnlyBuiltInProcessors && (hasCurrentTransaction || saveContext.IntegrationEventEmitters.Count > 0)
            );
    }

    // A domain event without a handler has nothing to run inside the transaction; its emitter is cleared after the
    // save either way.
    private static bool _HasHandledDomainEvent(HeadlessSaveEntryContext saveContext)
    {
        var pending = saveContext.PendingDomainEvents;

        for (var i = 0; i < pending.Count; i++)
        {
            if (saveContext.HasDomainEventHandler(pending[i].Payload.GetType()))
            {
                return true;
            }
        }

        return false;
    }

    private static bool _HasPostSaveInterceptor(DbContext context)
    {
        var dbContextOptions = context.GetService<IDbContextOptions>();
        return _PostSaveInterceptorCache.GetValue(dbContextOptions, _ComputeHasPostSaveInterceptor).Value;
    }

    private static bool _ComputePostSaveInterceptor(IDbContextOptions dbContextOptions)
    {
        var interceptors = dbContextOptions.FindExtension<CoreOptionsExtension>()?.Interceptors;

        if (interceptors is null)
        {
            return false;
        }

        foreach (var interceptor in interceptors)
        {
            if (interceptor is ISaveChangesInterceptor && _OverridesPostSave(interceptor.GetType()))
            {
                return true;
            }
        }

        return false;
    }

    private static bool _OverridesPostSave(Type interceptorType)
    {
        if (!typeof(SaveChangesInterceptor).IsAssignableFrom(interceptorType))
        {
            // Direct ISaveChangesInterceptor implementation: conservatively assume SavedChanges/SavedChangesAsync may run SQL.
            return true;
        }

        var syncMethod = interceptorType.GetMethod(
            nameof(SaveChangesInterceptor.SavedChanges),
            [typeof(SaveChangesCompletedEventData), typeof(int)]
        );
        var asyncMethod = interceptorType.GetMethod(
            nameof(SaveChangesInterceptor.SavedChangesAsync),
            [typeof(SaveChangesCompletedEventData), typeof(int), typeof(CancellationToken)]
        );

        return syncMethod?.DeclaringType != typeof(SaveChangesInterceptor)
            || asyncMethod?.DeclaringType != typeof(SaveChangesInterceptor);
    }

    private static bool _HasAuditEntries(IReadOnlyList<AuditLogEntryData>? auditEntries)
    {
        return auditEntries is { Count: > 0 };
    }

    /// <summary>
    /// Whether this save handed at least one occurrence to a handler or to the outbox bridge.
    /// </summary>
    private static bool _DispatchedOccurrences(HeadlessSaveEntryContext saveContext)
    {
        return saveContext.HandlerMayHaveChangedGraph || saveContext.IntegrationEventEmitters.Count > 0;
    }

    /// <summary>
    /// Whether a caller-owned save wrote rows into an observed unit that this context reached only through the
    /// connection it shares with the unit's context. Owned units stay replayable because their block re-runs the
    /// whole save, and the unit's own context stays replayable because its rows live in the tracker the owning
    /// pipeline replays.
    /// </summary>
    private static bool _WroteIntoObservedUnitThroughSibling(DbContext context, IUnitOfWork? unitOfWork, int written)
    {
        return written > 0
            && unitOfWork?.Resource is { IsOwned: false }
            && DbContextUnitOfWorkBinding.IsJoinedThroughConnection(context);
    }

    private static List<EntityEntry>? _CollectSavedWithoutOriginals(
        DbContext context,
        IReadOnlyList<EntityEntry>? entries
    )
    {
        if (
            entries is null
            || context is not IHeadlessDbContextRuntimeOwner { Runtime.HasEntitiesWithoutOriginals: true } owner
        )
        {
            return null;
        }

        List<EntityEntry>? saved = null;

        foreach (var entry in entries)
        {
            if (
                entry.State is EntityState.Added or EntityState.Modified or EntityState.Deleted
                && owner.Runtime.HasUnknownOriginalValues(entry)
            )
            {
                (saved ??= []).Add(entry);
            }
        }

        return saved;
    }

    private void _CompleteSuccessfulSave(
        DbContext context,
        HeadlessSaveEntryContext saveContext,
        HeadlessAuditSaveResult auditSave,
        bool acceptAllChangesOnSuccess
    )
    {
        auditPersistence.CompleteSuccessfulSave(context, auditSave, acceptAllChangesOnSuccess);
        saveContext.ClearEmitterMessages();
        // Released only here, so a save that fails keeps each entry's override and detached-tracking state for the retry.
        saveContext.ReleaseStampOverrides();

        if (
            acceptAllChangesOnSuccess
            && saveContext.SavedWithoutOriginals is { Count: > 0 } savedWithoutOriginals
            && context is IHeadlessDbContextRuntimeOwner owner
        )
        {
            owner.Runtime.ForgetUnknownOriginalValues(savedWithoutOriginals);
        }

        saveContext.SavedWithoutOriginals = null;
    }

    private void _CompleteCommittedSave(
        DbContext context,
        HeadlessSaveEntryContext saveContext,
        HeadlessAuditSaveResult auditSave,
        bool acceptAllChangesOnSuccess
    )
    {
        try
        {
            if (acceptAllChangesOnSuccess)
            {
                // Detach audit rows before AcceptAllChanges so EF avoids snapshotting JSON it is about to discard.
                auditPersistence.ReleaseEntries(auditSave);
                context.ChangeTracker.AcceptAllChanges();

                if (
                    saveContext.SavedWithoutOriginals is { Count: > 0 } savedWithoutOriginals
                    && context is IHeadlessDbContextRuntimeOwner owner
                )
                {
                    owner.Runtime.ForgetUnknownOriginalValues(savedWithoutOriginals);
                }
            }
        }
        catch (Exception exception)
        {
            _logger.LogPostCommitCleanupFaulted(exception);
        }

        try
        {
            _CompleteSuccessfulSave(context, saveContext, auditSave, acceptAllChangesOnSuccess: false);
        }
        catch (Exception exception)
        {
            _logger.LogPostCommitCleanupFaulted(exception);
        }
    }

    private readonly record struct AsyncSaveState(
        DbContext Context,
        HeadlessSaveEntryContext SaveContext,
        StrongBox<IReadOnlyList<AuditLogEntryData>?> AuditEntries,
        bool CapturesAgainAfterDrain,
        bool AcceptAllChangesOnSuccess,
        Func<bool, CancellationToken, Task<int>> BaseSaveChangesAsync,
        // Shared across the by-value state copies the execution strategy makes on retry, so the
        // completed-drain guard in _SaveWithinTransactionAsync survives a replay. See the publish loop there.
        StrongBox<bool> DomainEventsPublished,
        CancellationToken CancellationToken
    );

    private readonly record struct SaveState(
        DbContext Context,
        HeadlessSaveEntryContext SaveContext,
        StrongBox<IReadOnlyList<AuditLogEntryData>?> AuditEntries,
        bool CapturesAgainAfterDrain,
        bool AcceptAllChangesOnSuccess,
        Func<bool, int> BaseSaveChanges,
        // Shared across the by-value state copies the execution strategy makes on retry, so the
        // completed-drain guard in _SaveWithinTransaction survives a replay. See the publish loop there.
        StrongBox<bool> DomainEventsPublished
    );
}

/// <summary>
/// Coordinates the per-<c>SaveChanges</c> work of a <see cref="HeadlessDbContext"/>: runs the ordered
/// chain of <see cref="IHeadlessSaveEntryProcessor"/> stages, captures audit entries, dispatches local
/// messages within the active transaction, persists the entity batch, and enqueues distributed messages
/// post-success before committing.
/// </summary>
/// <remarks>
/// Implementations own the transaction boundary. When an explicit transaction is already on the context
/// the pipeline reuses it; otherwise it opens a transaction wrapped by the execution strategy, enlists it in a
/// unit of work for the save's duration, and completes that unit after the commit so audit and message-emitter
/// work commits atomically with the entity batch and after-commit work drains once the outcome is durable.
/// <para>
/// An owned save is not replayed once a local handler has returned, because a replay would not run it again and
/// whatever it wrote outside the change tracker would be lost with the failed attempt. A transient fault inside a
/// handler, or before any handler ran, still replays, and a replayed handler runs again from its start; local
/// handlers must remain replay-safe and avoid rollback-unsafe external effects. Once retry is prevented (by a
/// returned handler, or a participant such as a job write enlisted in the unit of work), any failure propagates
/// and requires a fresh context and graph. Caller-owned successful saves clear only their saved batches before physical commit; a known outer
/// rollback requires a fresh context and graph. Outbox storage can enlist atomically; delivery and external
/// effects remain at-least-once.
/// </para>
/// </remarks>
public interface IHeadlessSaveChangesPipeline
{
    /// <summary>
    /// Asynchronously executes the full Headless save pipeline: runs processors, captures audit entries,
    /// dispatches domain events, persists the entity batch, enqueues integration events, and commits.
    /// </summary>
    /// <param name="context">The EF Core context being saved.</param>
    /// <param name="baseSaveChangesAsync">The base <c>SaveChangesAsync</c> delegate from the context.</param>
    /// <param name="acceptAllChangesOnSuccess">Whether to accept all changes on success.</param>
    /// <param name="cancellationToken">A token to observe while waiting for the task to complete.</param>
    /// <returns>The number of state entries written to the database.</returns>
    Task<int> SaveChangesAsync(
        DbContext context,
        Func<bool, CancellationToken, Task<int>> baseSaveChangesAsync,
        bool acceptAllChangesOnSuccess,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Synchronously executes the full Headless save pipeline.
    /// </summary>
    /// <param name="context">The EF Core context being saved.</param>
    /// <param name="baseSaveChanges">The base <c>SaveChanges</c> delegate from the context.</param>
    /// <param name="acceptAllChangesOnSuccess">Whether to accept all changes on success.</param>
    /// <returns>The number of state entries written to the database.</returns>
    int SaveChanges(DbContext context, Func<bool, int> baseSaveChanges, bool acceptAllChangesOnSuccess);
}

internal static partial class HeadlessSaveChangesPipelineLog
{
    [LoggerMessage(
        EventId = 1,
        EventName = "HeadlessAuditDiscardFailedDuringExceptionPath",
        Level = LogLevel.Error,
        Message = "Audit discard failed during exception path; rethrowing the original SaveChanges exception."
    )]
    internal static partial void LogAuditDiscardFailed(this ILogger logger, Exception exception);

    [LoggerMessage(
        EventId = 2,
        EventName = "HeadlessUnitOfWorkRollbackFailedDuringExceptionPath",
        Level = LogLevel.Error,
        Message = "Rolling the save's unit of work back faulted during the exception path; rethrowing the original SaveChanges exception."
    )]
    internal static partial void LogUnitOfWorkRollbackFailed(this ILogger logger, Exception exception);

    [LoggerMessage(
        EventId = 3,
        EventName = "HeadlessPostCommitDrainFaulted",
        Level = LogLevel.Error,
        Message = "An after-commit callback faulted after the save committed; the save's result is returned and the relay recovers any enlisted work."
    )]
    internal static partial void LogPostCommitDrainFaulted(this ILogger logger, Exception exception);

    [LoggerMessage(
        EventId = 4,
        EventName = "HeadlessPostCommitCleanupFaulted",
        Level = LogLevel.Error,
        Message = "Cleanup faulted after the save committed. The save's result is returned. Discard the affected DbContext before saving again."
    )]
    internal static partial void LogPostCommitCleanupFaulted(this ILogger logger, Exception exception);
}
