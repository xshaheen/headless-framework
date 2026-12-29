// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Metadata;

namespace Headless.EntityFramework;

/// <summary>
/// Terminal save-entry processor that enqueues lifecycle domain events
/// (<c>EntityCreatedEventData</c>, <c>EntityUpdatedEventData</c>, <c>EntityDeletedEventData</c>,
/// <c>EntityChangedEventData</c>) on entities that implement <c>IDomainEventEmitter</c>.
/// </summary>
/// <remarks>
/// This processor runs last (terminal stage) so all preceding processors can mutate entities before
/// domain events are collected. Events are published by the save pipeline within the active
/// transaction before the database write. A completed local drain is retained across persistence
/// retries; failed handler entry has no per-handler checkpoint and must remain replay-safe. Entities that do not implement <c>IDomainEventEmitter</c> are silently skipped.
/// <para>
/// <c>EntityUpdatedEventData</c> is only emitted when at least one non-generated, non-foreign-key
/// property, complex property, or complex collection changed to avoid spurious update events on
/// concurrency-stamp-only saves.
/// </para>
/// </remarks>
public sealed class HeadlessLocalEventSaveEntryProcessor : IHeadlessSaveEntryProcessor
{
    /// <summary>
    /// Enqueues the appropriate lifecycle domain event on the entity based on its current
    /// <see cref="EntityState"/>. No-ops for entities that do not implement <c>IDomainEventEmitter</c>.
    /// </summary>
    /// <remarks>
    /// With the built-in dispatcher, an event type that no handler is registered for is not enqueued: nobody would
    /// observe it, and enqueueing it would make the save open a transaction to dispatch nothing.
    /// </remarks>
    /// <param name="entry">The tracked entity entry to inspect.</param>
    /// <param name="context">The per-save scratchpad that knows which event types have handlers.</param>
    public void Process(EntityEntry entry, HeadlessSaveEntryContext context)
    {
        if (
            entry.Entity is not IDomainEventEmitter emitter
            || entry.State is not (EntityState.Added or EntityState.Modified or EntityState.Deleted)
        )
        {
            return;
        }

        var events = EntityLifecycleEvents.Of(entry.Entity.GetType());

        switch (entry.State)
        {
            case EntityState.Added:
                _Publish(emitter, context, events.Created);
                break;
            case EntityState.Modified:
                var publishUpdated =
                    !context.HasMarkedUpdatedLifecycleEvent(emitter)
                    && context.HasDomainEventHandler(events.Updated.PayloadType);
                var publishChanged =
                    !context.HasMarkedChangedLifecycleEvent(emitter)
                    && context.HasDomainEventHandler(events.Changed.PayloadType);

                // The property scan allocates a PropertyEntry per property, so it runs only when an un-emitted update
                // or change event could still reach a handler.
                if ((!publishUpdated && !publishChanged) || !_HasDomainModifiedProperties(entry))
                {
                    return;
                }

                if (publishUpdated && context.TryMarkUpdatedLifecycleEvent(emitter))
                {
                    emitter.AddDomainEvent(events.Updated.Create(emitter));
                }

                break;
            case EntityState.Deleted:
                _Publish(emitter, context, events.Deleted);
                break;
        }

        if (context.HasDomainEventHandler(events.Changed.PayloadType) && context.TryMarkChangedLifecycleEvent(emitter))
        {
            emitter.AddDomainEvent(events.Changed.Create(emitter));
        }
    }

    private static void _Publish(
        IDomainEventEmitter entity,
        HeadlessSaveEntryContext context,
        EntityLifecycleEvent lifecycleEvent
    )
    {
        if (context.HasDomainEventHandler(lifecycleEvent.PayloadType))
        {
            entity.AddDomainEvent(lifecycleEvent.Create(entity));
        }
    }

    private static bool _HasDomainModifiedProperties(EntityEntry entry)
    {
        return entry.Properties.Any(_IsDomainModified)
            || entry.ComplexProperties.Any(_IsComplexModified)
            || entry.ComplexCollections.Any(static c => c.IsModified);
    }

    private static bool _IsComplexModified(ComplexPropertyEntry complex)
    {
        return complex.IsModified
            || complex.ComplexProperties.Any(_IsComplexModified)
            || complex.ComplexCollections.Any(static c => c.IsModified);
    }

    private static bool _IsDomainModified(PropertyEntry property)
    {
        return property is { IsModified: true, Metadata.ValueGenerated: ValueGenerated.Never or ValueGenerated.OnAdd }
            && !property.Metadata.IsForeignKey();
    }
}
