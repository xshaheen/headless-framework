// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Runtime.ExceptionServices;
using Headless.Context;
using Headless.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;

namespace Headless.EntityFramework;

/// <summary>
/// Per-<c>SaveChanges</c> scratchpad threaded through the processor chain. Holds the active
/// <see cref="DbContext"/> and the message-emitter snapshots collected this round.
/// </summary>
public sealed class HeadlessSaveEntryContext(DbContext dbContext, string? tenantId = null)
{
    // Constructor parameters are positional — documented via the type summary and property docs.
    /// <summary>Active EF Core context for this save.</summary>
    public DbContext DbContext { get; } = dbContext;

    /// <summary>Ambient tenant identifier captured for this save round.</summary>
    public string? TenantId { get; } = tenantId;

    // The event buffers are created on first write: most saves carry no events, and every save builds a context.
    private List<EmitterDomainEvents>? _domainEventEmitters;
    private List<EmitterIntegrationEvents>? _integrationEventEmitters;
    private List<EventContext<object>>? _pendingDomainEvents;
    private HashSet<string>? _queuedDomainIds;
    private HashSet<object>? _emittedChangedLifecycleEntities;
    private HashSet<object>? _emittedUpdatedLifecycleEntities;
    private StampActor? _stampActor;
    private StampActor? _principalIds;
    private List<object>? _stampOverrides;

    /// <summary>
    /// Domain-event emitters collected during processing. Internal plumbing between the terminal
    /// collector processor and the save pipeline; the pipeline publishes the events within the active
    /// transaction and then clears them via <see cref="ClearEmitterMessages"/>.
    /// </summary>
    internal IReadOnlyList<EmitterDomainEvents> DomainEventEmitters =>
        _domainEventEmitters ?? (IReadOnlyList<EmitterDomainEvents>)[];

    /// <summary>
    /// Integration-event emitters collected during processing. Internal plumbing consumed by the save
    /// pipeline to enqueue events into the outbox for post-commit delivery.
    /// </summary>
    internal IReadOnlyList<EmitterIntegrationEvents> IntegrationEventEmitters =>
        _integrationEventEmitters ?? (IReadOnlyList<EmitterIntegrationEvents>)[];

    internal bool CommitStarted { get; set; }

    /// <summary>
    /// The tracker snapshot the pipeline is processing right now. Processors that must look up other tracked entries
    /// read it instead of enumerating the tracker, whose every enumeration runs change detection.
    /// </summary>
    internal IReadOnlyList<EntityEntry>? TrackedEntries { get; set; }

    /// <summary>
    /// Attached entities with unknown original values that this save is writing, so the runtime forgets them once
    /// the save succeeds while keeping them remembered across retries and leaving untouched attached stubs alone.
    /// </summary>
    internal List<EntityEntry>? SavedWithoutOriginals { get; set; }

    /// <summary>The owners in <see cref="TrackedEntries"/> indexed by key, built when an owned entry is first guarded.</summary>
    internal HeadlessOwnerIndex? OwnerIndex { get; set; }

    internal ExceptionDispatchInfo? NonRetryableFailure { get; set; }

    /// <summary>
    /// Mutating <see cref="EntityState"/> values each entity has already been processed for in this save,
    /// built only when a domain-event handler is about to run.
    /// </summary>
    internal Dictionary<object, ProcessedEntryStates>? ProcessedEntityStates { get; set; }

    /// <summary>
    /// Whether <c>EntityChangedEventData</c> has already been emitted for <paramref name="entity"/> in this save.
    /// </summary>
    internal bool HasMarkedChangedLifecycleEvent(object entity) =>
        _emittedChangedLifecycleEntities?.Contains(entity) is true;

    /// <summary>
    /// Marks that <c>EntityChangedEventData</c> has been emitted for <paramref name="entity"/> in this save.
    /// Returns <see langword="false"/> when already emitted so an entity transitioning across mutating states
    /// emits <c>EntityChangedEventData</c> only once.
    /// </summary>
    internal bool TryMarkChangedLifecycleEvent(object entity) =>
        (_emittedChangedLifecycleEntities ??= [with(ReferenceEqualityComparer.Instance)]).Add(entity);

    /// <summary>
    /// Whether <c>EntityUpdatedEventData</c> has already been emitted for <paramref name="entity"/> in this save.
    /// </summary>
    internal bool HasMarkedUpdatedLifecycleEvent(object entity) =>
        _emittedUpdatedLifecycleEntities?.Contains(entity) is true;

    /// <summary>
    /// Marks that <c>EntityUpdatedEventData</c> has been emitted for <paramref name="entity"/> in this save.
    /// Returns <see langword="false"/> when already emitted so re-checking a modified entity during domain-event
    /// recollection emits <c>EntityUpdatedEventData</c> only once.
    /// </summary>
    internal bool TryMarkUpdatedLifecycleEvent(object entity) =>
        (_emittedUpdatedLifecycleEntities ??= [with(ReferenceEqualityComparer.Instance)]).Add(entity);

    internal Dictionary<IDomainEventEmitter, HashSet<string>> CapturedDomainIdsByEmitter =>
        field ??= [with(ReferenceEqualityComparer.Instance)];

    internal Dictionary<IIntegrationEventEmitter, HashSet<string>> CapturedIntegrationIdsByEmitter =>
        field ??= [with(ReferenceEqualityComparer.Instance)];

    internal IReadOnlyList<EventContext<object>> PendingDomainEvents =>
        _pendingDomainEvents ?? (IReadOnlyList<EventContext<object>>)[];

    internal void AddDomainEventEmitter(EmitterDomainEvents emitter) => (_domainEventEmitters ??= []).Add(emitter);

    internal void AddIntegrationEventEmitter(EmitterIntegrationEvents emitter) =>
        (_integrationEventEmitters ??= []).Add(emitter);

    /// <summary>Queues an occurrence for dispatch unless another emitter already queued the same one.</summary>
    internal void QueueDomainEvent(EventContext<object> occurrence)
    {
        if ((_queuedDomainIds ??= [with(StringComparer.Ordinal)]).Add(occurrence.EventId))
        {
            (_pendingDomainEvents ??= []).Add(occurrence);
        }
    }

    /// <summary>
    /// The actor this save stamps in audit actor ids, resolved once per save: the scope open when the save runs governs
    /// every entry. Outside every scope it is the signed-in user's ids, read once and shared with the audit log, because
    /// an <see cref="ICurrentUser"/> may re-scan its claims on every read.
    /// </summary>
    internal StampActor GetStampActor(ICurrentStampActor stampActor, ICurrentUser currentUser) =>
        _stampActor ??= stampActor.Override ?? GetPrincipalIds(currentUser);

    /// <summary>
    /// The signed-in user's ids the audit log records for this save, read from <paramref name="currentUser"/> once per
    /// save. They stay the acting principal's even inside an <see cref="ICurrentStampActor.Change"/> scope.
    /// </summary>
    internal StampActor GetPrincipalIds(ICurrentUser currentUser) =>
        _principalIds ??= new StampActor(currentUser.UserId, currentUser.AccountId);

    /// <summary>Records that this save stamps <paramref name="entity"/> with its own actor override.</summary>
    internal void TrackStampOverride(object entity) => (_stampOverrides ??= []).Add(entity);

    /// <summary>Removes the actor overrides this save used, once the save has succeeded.</summary>
    internal void ReleaseStampOverrides()
    {
        if (_stampOverrides is null)
        {
            return;
        }

        foreach (var entity in _stampOverrides)
        {
            HeadlessEntryStampActors.Remove(entity);
        }

        _stampOverrides = null;
    }

    internal int DomainEventCursor { get; set; }

    /// <summary>
    /// Whether a domain-event handler may have run during this save's drain, and so changed the tracked graph after the
    /// first snapshot and audit capture.
    /// </summary>
    internal bool HandlerMayHaveChangedGraph { get; set; }

    /// <summary>Whether a domain-event handler may have run since <see cref="TrackedEntries"/> was taken.</summary>
    internal bool GraphChangedSinceSnapshot { get; set; }

    /// <summary>
    /// Answers whether a domain-event payload type has a registered handler, or <see langword="null"/> when the
    /// dispatcher cannot tell, in which case every payload counts as handled.
    /// </summary>
    internal Func<Type, bool>? DomainEventHandlerFilter { get; init; }

    /// <summary>Whether dispatching a payload of <paramref name="payloadType"/> could reach a handler.</summary>
    internal bool HasDomainEventHandler(Type payloadType) => DomainEventHandlerFilter?.Invoke(payloadType) ?? true;

    /// <summary>Clears the event buffers on each captured emitter once they have been dispatched.</summary>
    internal void ClearEmitterMessages()
    {
        if (_integrationEventEmitters is not null)
        {
            foreach (var emitter in _integrationEventEmitters)
            {
                emitter.Emitter.ClearIntegrationEvents(emitter.Events);
            }
        }

        if (_domainEventEmitters is not null)
        {
            foreach (var emitter in _domainEventEmitters)
            {
                emitter.Emitter.ClearDomainEvents(emitter.Events);
            }
        }
    }
}

[Flags]
internal enum ProcessedEntryStates
{
    None = 0,
    Added = 1 << 0,
    Modified = 1 << 1,
    Deleted = 1 << 2,
}
