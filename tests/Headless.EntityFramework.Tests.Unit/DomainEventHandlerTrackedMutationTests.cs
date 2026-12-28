// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.AuditLog;
using Headless.Context;
using Headless.Domain;
using Headless.EntityFramework;
using Headless.Primitives;
using Headless.Testing.Tests;
using Headless.UnitOfWork;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;

namespace Tests;

/// <summary>
/// When a domain-event handler changes the state of an already-tracked entity during a save
/// (<c>Unchanged -> Modified</c>, <c>Unchanged -> Deleted</c>, or <c>Modified -> Deleted</c>), the save
/// pipeline runs the full processor chain for the new state so stamps, concurrency tokens, lifecycle
/// events, custom processors, and audit rows stay consistent.
/// </summary>
public sealed class DomainEventHandlerTrackedMutationTests : TestBase
{
    private static readonly DateTimeOffset _InitialTime = new(2026, 6, 1, 10, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset _DeleteTime = new(2026, 6, 1, 11, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset _MutationTime = new(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task should_process_unchanged_tracked_entity_modified_by_domain_event_handler(
        bool synchronous,
        bool withUnitOfWork
    )
    {
        // given
        await using var harness = await Harness.CreateAsync(HandlerAction.ModifyTarget);
        var (triggerId, targetId, untouchedId, initialStamp) = await harness.SeedAsync();
        harness.TimeProvider.SetUtcNow(_MutationTime);
        harness.CurrentUser.UserId.Returns((UserId)"editor-2");
        harness.ResetEvidence();

        string untouchedStamp = "";

        // when
        await harness.RunAndSaveAsync(synchronous, withUnitOfWork, async (db, ct) =>
        {
            var trigger = await db.Triggers.SingleAsync(x => x.Id == triggerId, ct);
            _ = await db.Targets.SingleAsync(x => x.Id == targetId, ct);
            var untouched = await db.Targets.SingleAsync(x => x.Id == untouchedId, ct);
            untouchedStamp = untouched.ConcurrencyStamp;

            trigger.Title = "triggered";
            trigger.Emit(targetId);
        });

        // then: target received update stamps, a rotated concurrency stamp, one lifecycle pair, processor call, and audit row
        var reloadedTarget = await harness
            .CreateContext()
            .Targets.AsNoTracking()
            .SingleAsync(x => x.Id == targetId, AbortToken);
        reloadedTarget.Name.Should().Be("updated-by-handler");
        reloadedTarget.ConcurrencyStamp.Should().NotBeNullOrEmpty().And.NotBe(initialStamp);
        reloadedTarget.UpdatedAt.Should().Be(_MutationTime);
        reloadedTarget.UpdatedById.Should().Be((UserId)"editor-2");

        harness
            .LifecycleEvents.Should()
            .ContainSingle(e => e.EventType == typeof(EntityUpdatedEventData<TargetEntity>) && e.EntityId == targetId);
        harness
            .LifecycleEvents.Should()
            .ContainSingle(e => e.EventType == typeof(EntityChangedEventData<TargetEntity>) && e.EntityId == targetId);
        harness
            .CustomProcessorCalls.Should()
            .ContainSingle(c => c.EntityId == targetId && c.State == EntityState.Modified);
        harness
            .AuditStore.Saved.Should()
            .ContainSingle(a =>
                string.Equals(a.EntityId, targetId.ToString(), StringComparison.Ordinal)
                && a.ChangeType == AuditChangeType.Updated
            );

        // untouched tracked entity stays untouched
        var reloadedUntouched = await harness
            .CreateContext()
            .Targets.AsNoTracking()
            .SingleAsync(x => x.Id == untouchedId, AbortToken);
        reloadedUntouched.ConcurrencyStamp.Should().Be(untouchedStamp);
        reloadedUntouched.UpdatedAt.Should().BeNull();
        harness.LifecycleEvents.Should().NotContain(e => e.EntityId == untouchedId);
        harness.CustomProcessorCalls.Should().NotContain(c => c.EntityId == untouchedId);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task should_stamp_soft_delete_on_unchanged_tracked_entity_soft_deleted_by_domain_event_handler(
        bool synchronous,
        bool withUnitOfWork
    )
    {
        // given
        await using var harness = await Harness.CreateAsync(HandlerAction.SoftDeleteTarget);
        var (triggerId, targetId, _, initialStamp) = await harness.SeedAsync();
        harness.TimeProvider.SetUtcNow(_MutationTime);
        harness.CurrentUser.UserId.Returns((UserId)"deleter-2");
        harness.ResetEvidence();

        // when
        await harness.RunAndSaveAsync(synchronous, withUnitOfWork, async (db, ct) =>
        {
            var trigger = await db.Triggers.SingleAsync(x => x.Id == triggerId, ct);
            _ = await db.Targets.SingleAsync(x => x.Id == targetId, ct);

            trigger.Title = "triggered";
            trigger.Emit(targetId);
        });

        // then
        var reloaded = await harness
            .CreateContext()
            .Targets.IgnoreNotDeletedFilter()
            .AsNoTracking()
            .SingleAsync(x => x.Id == targetId, AbortToken);
        reloaded.IsDeleted.Should().BeTrue();
        reloaded.DeletedAt.Should().Be(_MutationTime);
        reloaded.DeletedById.Should().Be((UserId)"deleter-2");
        reloaded.UpdatedAt.Should().Be(_MutationTime);
        reloaded.UpdatedById.Should().Be((UserId)"deleter-2");
        reloaded.ConcurrencyStamp.Should().NotBeNullOrEmpty().And.NotBe(initialStamp);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task should_process_unchanged_tracked_entity_deleted_by_domain_event_handler(
        bool synchronous,
        bool withUnitOfWork
    )
    {
        // given
        await using var harness = await Harness.CreateAsync(HandlerAction.RemoveTarget);
        var (triggerId, targetId, untouchedId, _) = await harness.SeedAsync();
        harness.ResetEvidence();

        // when
        await harness.RunAndSaveAsync(synchronous, withUnitOfWork, async (db, ct) =>
        {
            var trigger = await db.Triggers.SingleAsync(x => x.Id == triggerId, ct);
            _ = await db.Targets.SingleAsync(x => x.Id == targetId, ct);
            _ = await db.Targets.SingleAsync(x => x.Id == untouchedId, ct);

            trigger.Title = "triggered";
            trigger.Emit(targetId);
        });

        // then
        (await harness.CreateContext().Targets.IgnoreNotDeletedFilter().AnyAsync(x => x.Id == targetId, AbortToken))
            .Should()
            .BeFalse();
        harness
            .LifecycleEvents.Should()
            .ContainSingle(e => e.EventType == typeof(EntityDeletedEventData<TargetEntity>) && e.EntityId == targetId);
        harness
            .LifecycleEvents.Should()
            .ContainSingle(e => e.EventType == typeof(EntityChangedEventData<TargetEntity>) && e.EntityId == targetId);
        harness
            .CustomProcessorCalls.Should()
            .ContainSingle(c => c.EntityId == targetId && c.State == EntityState.Deleted);
        harness
            .AuditStore.Saved.Should()
            .ContainSingle(a =>
                string.Equals(a.EntityId, targetId.ToString(), StringComparison.Ordinal)
                && a.ChangeType == AuditChangeType.Deleted
            );
        harness.CustomProcessorCalls.Should().NotContain(c => c.EntityId == untouchedId);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task should_process_modified_tracked_entity_deleted_by_domain_event_handler_without_duplicate_changed_event(
        bool synchronous,
        bool withUnitOfWork
    )
    {
        // given
        await using var harness = await Harness.CreateAsync(HandlerAction.RemoveTarget);
        var (triggerId, targetId, _, _) = await harness.SeedAsync();
        harness.ResetEvidence();

        // when: target starts Modified, and the trigger's handler removes it
        await harness.RunAndSaveAsync(synchronous, withUnitOfWork, async (db, ct) =>
        {
            var trigger = await db.Triggers.SingleAsync(x => x.Id == triggerId, ct);
            var target = await db.Targets.SingleAsync(x => x.Id == targetId, ct);

            trigger.Title = "triggered";
            trigger.Emit(targetId);
            target.Name = "modified-before-remove";
        });

        // then: row is deleted, EntityDeleted fires once, EntityChanged fires once (not twice), processor saw Deleted, audit recorded Deleted
        (await harness.CreateContext().Targets.IgnoreNotDeletedFilter().AnyAsync(x => x.Id == targetId, AbortToken))
            .Should()
            .BeFalse();
        harness
            .LifecycleEvents.Should()
            .ContainSingle(e => e.EventType == typeof(EntityDeletedEventData<TargetEntity>) && e.EntityId == targetId);
        harness
            .LifecycleEvents.Should()
            .ContainSingle(e => e.EventType == typeof(EntityChangedEventData<TargetEntity>) && e.EntityId == targetId);
        harness
            .CustomProcessorCalls.Where(c => c.EntityId == targetId)
            .Select(c => c.State)
            .Should()
            .Equal(EntityState.Modified, EntityState.Deleted);
        harness
            .AuditStore.Saved.Should()
            .ContainSingle(a =>
                string.Equals(a.EntityId, targetId.ToString(), StringComparison.Ordinal)
                && a.ChangeType == AuditChangeType.Deleted
            );
    }

    [Fact]
    public async Task should_terminate_without_reprocessing_when_handlers_toggle_an_entity_between_states()
    {
        // given: trigger handler removes target (Unchanged -> Deleted), and target's Deleted handler flips it back to Modified
        await using var harness = await Harness.CreateAsync(
            HandlerAction.RemoveTarget,
            restoreToModifiedOnDelete: true
        );
        var (triggerId, targetId, _, initialStamp) = await harness.SeedAsync();
        harness.TimeProvider.SetUtcNow(_MutationTime);
        harness.CurrentUser.UserId.Returns((UserId)"editor-2");
        harness.ResetEvidence();

        var db = harness.CreateContext();
        var trigger = await db.Triggers.SingleAsync(x => x.Id == triggerId, AbortToken);
        _ = await db.Targets.SingleAsync(x => x.Id == targetId, AbortToken);

        // when
        trigger.Title = "triggered";
        trigger.Emit(targetId);
        await harness.SaveAsync(db, synchronous: false, withUnitOfWork: false);

        // then: terminates cleanly, each state processed at most once, EntityChanged emitted once
        var reloaded = await harness
            .CreateContext()
            .Targets.AsNoTracking()
            .SingleAsync(x => x.Id == targetId, AbortToken);
        reloaded.Name.Should().Be("flipped-back-to-modified");
        reloaded.ConcurrencyStamp.Should().NotBeNullOrEmpty().And.NotBe(initialStamp);
        reloaded.UpdatedAt.Should().Be(_MutationTime);
        harness
            .LifecycleEvents.Should()
            .ContainSingle(e => e.EventType == typeof(EntityDeletedEventData<TargetEntity>) && e.EntityId == targetId);
        harness
            .LifecycleEvents.Should()
            .ContainSingle(e => e.EventType == typeof(EntityUpdatedEventData<TargetEntity>) && e.EntityId == targetId);
        harness
            .LifecycleEvents.Should()
            .ContainSingle(e => e.EventType == typeof(EntityChangedEventData<TargetEntity>) && e.EntityId == targetId);
        harness
            .CustomProcessorCalls.Where(c => c.EntityId == targetId)
            .Select(c => c.State)
            .Should()
            .Equal(EntityState.Deleted, EntityState.Modified);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task should_stamp_soft_delete_when_modified_entity_is_soft_deleted_by_domain_event_handler(
        bool synchronous,
        bool withUnitOfWork
    )
    {
        // given
        await using var harness = await Harness.CreateAsync(HandlerAction.SoftDeleteTarget);
        var (triggerId, targetId, _, initialStamp) = await harness.SeedAsync();
        harness.TimeProvider.SetUtcNow(_MutationTime);
        harness.CurrentUser.UserId.Returns((UserId)"editor-2");
        harness.ResetEvidence();

        // when: target starts Modified, and the trigger's handler soft-deletes it
        await harness.RunAndSaveAsync(synchronous, withUnitOfWork, async (db, ct) =>
        {
            var trigger = await db.Triggers.SingleAsync(x => x.Id == triggerId, ct);
            var target = await db.Targets.SingleAsync(x => x.Id == targetId, ct);

            target.Name = "modified-before-soft-delete";
            trigger.Title = "triggered";
            trigger.Emit(targetId);
        });

        // then: soft-delete stamps are written, concurrency stamp rotated once, update events fired once
        var reloaded = await harness
            .CreateContext()
            .Targets.IgnoreNotDeletedFilter()
            .AsNoTracking()
            .SingleAsync(x => x.Id == targetId, AbortToken);
        reloaded.Name.Should().Be("modified-before-soft-delete");
        reloaded.IsDeleted.Should().BeTrue();
        reloaded.UpdatedAt.Should().Be(_MutationTime);
        reloaded.UpdatedById.Should().Be((UserId)"editor-2");
        reloaded.DeletedAt.Should().Be(_MutationTime);
        reloaded.DeletedById.Should().Be((UserId)"editor-2");
        reloaded.RestoredAt.Should().BeNull();
        reloaded.RestoredById.Should().BeNull();
        harness.ObservedConcurrencyStampInHandler.Should().NotBeNullOrEmpty().And.NotBe(initialStamp);
        reloaded.ConcurrencyStamp.Should().Be(harness.ObservedConcurrencyStampInHandler);

        harness
            .LifecycleEvents.Should()
            .ContainSingle(e => e.EventType == typeof(EntityUpdatedEventData<TargetEntity>) && e.EntityId == targetId);
        harness
            .LifecycleEvents.Should()
            .ContainSingle(e => e.EventType == typeof(EntityChangedEventData<TargetEntity>) && e.EntityId == targetId);
        harness
            .AuditStore.Saved.Should()
            .ContainSingle(a =>
                string.Equals(a.EntityId, targetId.ToString(), StringComparison.Ordinal)
                && a.ChangeType == AuditChangeType.Updated
            );
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task should_stamp_restore_when_modified_soft_deleted_entity_is_restored_by_domain_event_handler(
        bool synchronous,
        bool withUnitOfWork
    )
    {
        // given: target is already soft-deleted from a prior save
        await using var harness = await Harness.CreateAsync(HandlerAction.RestoreTarget);
        var (triggerId, targetId, _, _) = await harness.SeedAsync();

        harness.TimeProvider.SetUtcNow(_DeleteTime);
        harness.CurrentUser.UserId.Returns((UserId)"deleter-1");
        string stampBeforeRestore;
        {
            var deleteDb = harness.CreateContext();
            var toDelete = await deleteDb.Targets.SingleAsync(x => x.Id == targetId, AbortToken);
            toDelete.IsDeleted = true;
            await deleteDb.SaveChangesAsync(AbortToken);
            stampBeforeRestore = toDelete.ConcurrencyStamp;
        }

        harness.TimeProvider.SetUtcNow(_MutationTime);
        harness.CurrentUser.UserId.Returns((UserId)"restorer-2");
        harness.ResetEvidence();

        // when: soft-deleted target starts Modified, and the trigger's handler restores it
        await harness.RunAndSaveAsync(synchronous, withUnitOfWork, async (db, ct) =>
        {
            var trigger = await db.Triggers.SingleAsync(x => x.Id == triggerId, ct);
            var target = await db.Targets.IgnoreNotDeletedFilter().SingleAsync(x => x.Id == targetId, ct);

            target.Name = "modified-before-restore";
            trigger.Title = "triggered";
            trigger.Emit(targetId);
        });

        // then: restore stamps are written, delete history stays, concurrency stamp rotated once, update events fired once
        var reloaded = await harness
            .CreateContext()
            .Targets.IgnoreNotDeletedFilter()
            .AsNoTracking()
            .SingleAsync(x => x.Id == targetId, AbortToken);
        reloaded.Name.Should().Be("modified-before-restore");
        reloaded.IsDeleted.Should().BeFalse();
        reloaded.UpdatedAt.Should().Be(_MutationTime);
        reloaded.UpdatedById.Should().Be((UserId)"restorer-2");
        reloaded.DeletedAt.Should().Be(_DeleteTime);
        reloaded.DeletedById.Should().Be((UserId)"deleter-1");
        reloaded.RestoredAt.Should().Be(_MutationTime);
        reloaded.RestoredById.Should().Be((UserId)"restorer-2");
        harness.ObservedConcurrencyStampInHandler.Should().NotBeNullOrEmpty().And.NotBe(stampBeforeRestore);
        reloaded.ConcurrencyStamp.Should().Be(harness.ObservedConcurrencyStampInHandler);

        harness
            .LifecycleEvents.Should()
            .ContainSingle(e => e.EventType == typeof(EntityUpdatedEventData<TargetEntity>) && e.EntityId == targetId);
        harness
            .LifecycleEvents.Should()
            .ContainSingle(e => e.EventType == typeof(EntityChangedEventData<TargetEntity>) && e.EntityId == targetId);
        harness
            .AuditStore.Saved.Should()
            .ContainSingle(a =>
                string.Equals(a.EntityId, targetId.ToString(), StringComparison.Ordinal)
                && a.ChangeType == AuditChangeType.Updated
            );
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task should_emit_update_events_when_fk_only_modified_entity_gets_domain_change_in_handler(
        bool synchronous,
        bool withUnitOfWork
    )
    {
        // given: linked item whose first change is only its foreign key (no domain property modified yet)
        await using var harness = await Harness.CreateAsync(HandlerAction.ModifyLinkedItemLabel);
        var (trigger1Id, trigger2Id, itemId) = await harness.SeedLinkedItemAsync();
        harness.ResetEvidence();

        // when: pass 1 sees only an FK change on item; the handler then modifies a domain property on item
        await harness.RunAndSaveAsync(synchronous, withUnitOfWork, async (db, ct) =>
        {
            var trigger1 = await db.Triggers.SingleAsync(x => x.Id == trigger1Id, ct);
            var item = await db.LinkedItems.SingleAsync(x => x.Id == itemId, ct);

            item.TriggerId = trigger2Id;
            trigger1.Title = "triggered";
            trigger1.Emit(itemId);
        });

        // then: both EntityUpdated and EntityChanged fire once for item
        var reloaded = await harness
            .CreateContext()
            .LinkedItems.AsNoTracking()
            .SingleAsync(x => x.Id == itemId, AbortToken);
        reloaded.TriggerId.Should().Be(trigger2Id);
        reloaded.Label.Should().Be("domain-changed-by-handler");

        harness
            .LifecycleEvents.Should()
            .ContainSingle(e =>
                e.EventType == typeof(EntityUpdatedEventData<LinkedItemEntity>) && e.EntityId == itemId
            );
        harness
            .LifecycleEvents.Should()
            .ContainSingle(e =>
                e.EventType == typeof(EntityChangedEventData<LinkedItemEntity>) && e.EntityId == itemId
            );
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task should_emit_update_events_once_when_ordinary_modified_entity_is_also_mutated_by_handler(
        bool synchronous,
        bool withUnitOfWork
    )
    {
        // given
        await using var harness = await Harness.CreateAsync(HandlerAction.ModifyTarget);
        var (triggerId, targetId, _, initialStamp) = await harness.SeedAsync();
        harness.TimeProvider.SetUtcNow(_MutationTime);
        harness.CurrentUser.UserId.Returns((UserId)"editor-2");
        harness.ResetEvidence();

        // when: target already has a domain change in pass 1, and the handler modifies it again
        await harness.RunAndSaveAsync(synchronous, withUnitOfWork, async (db, ct) =>
        {
            var trigger = await db.Triggers.SingleAsync(x => x.Id == triggerId, ct);
            var target = await db.Targets.SingleAsync(x => x.Id == targetId, ct);

            target.Name = "modified-before-handler";
            trigger.Title = "triggered";
            trigger.Emit(targetId);
        });

        // then: update and changed lifecycle events fire once each, concurrency stamp rotates once
        var reloaded = await harness
            .CreateContext()
            .Targets.AsNoTracking()
            .SingleAsync(x => x.Id == targetId, AbortToken);
        reloaded.Name.Should().Be("updated-by-handler");
        harness.ObservedConcurrencyStampInHandler.Should().NotBeNullOrEmpty().And.NotBe(initialStamp);
        reloaded.ConcurrencyStamp.Should().Be(harness.ObservedConcurrencyStampInHandler);

        harness
            .LifecycleEvents.Should()
            .ContainSingle(e => e.EventType == typeof(EntityUpdatedEventData<TargetEntity>) && e.EntityId == targetId);
        harness
            .LifecycleEvents.Should()
            .ContainSingle(e => e.EventType == typeof(EntityChangedEventData<TargetEntity>) && e.EntityId == targetId);
    }

    private enum HandlerAction
    {
        ModifyTarget,
        SoftDeleteTarget,
        RestoreTarget,
        RemoveTarget,
        ModifyLinkedItemLabel,
    }

    public sealed record TriggerFired(Guid TargetId);

    public sealed class TriggerEntity : AggregateRoot<Guid>
    {
        public string Title { get; set; } = "";

        public void Emit(Guid targetId) => AddDomainEvent(new TriggerFired(targetId));
    }

    public sealed class TargetEntity
        : AggregateRoot<Guid>,
            ICreateAudit<UserId>,
            IUpdateAudit<UserId>,
            IDeleteAudit<UserId>,
            IHasConcurrencyStamp
    {
        public string Name { get; set; } = "";

        public DateTimeOffset CreatedAt { get; }

        public UserId? CreatedById { get; }

        public DateTimeOffset? UpdatedAt { get; }

        public UserId? UpdatedById { get; }

        public bool IsDeleted { get; set; }

        public DateTimeOffset? DeletedAt { get; }

        public UserId? DeletedById { get; }

        public DateTimeOffset? RestoredAt { get; }

        public UserId? RestoredById { get; }

        public string ConcurrencyStamp { get; } = null!;
    }

    public sealed class LinkedItemEntity : AggregateRoot<Guid>
    {
        public Guid TriggerId { get; set; }

        public string Label { get; set; } = "";
    }

    public sealed class MutationDbContext(DbContextOptions options) : HeadlessDbContext(options)
    {
        public DbSet<TriggerEntity> Triggers => Set<TriggerEntity>();

        public DbSet<TargetEntity> Targets => Set<TargetEntity>();

        public DbSet<LinkedItemEntity> LinkedItems => Set<LinkedItemEntity>();

        public override string DefaultSchema => "";

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            base.OnModelCreating(modelBuilder);
            modelBuilder.Entity<TriggerEntity>().IsAudited();
            modelBuilder.Entity<TargetEntity>().IsAudited();
            modelBuilder
                .Entity<LinkedItemEntity>()
                .HasOne<TriggerEntity>()
                .WithMany()
                .HasForeignKey(x => x.TriggerId)
                .OnDelete(DeleteBehavior.Restrict);
        }
    }

    private sealed class HandlerState
    {
        public string? ObservedConcurrencyStamp { get; set; }
    }

    private sealed record HandlerConfig(HandlerAction Action, bool RestoreToModifiedOnDelete = false);

    private sealed class TriggerHandler(MutationDbContext db, HandlerConfig config, HandlerState state)
        : IDomainEventHandler<TriggerFired>
    {
        public ValueTask HandleAsync(EventContext<TriggerFired> context, CancellationToken cancellationToken = default)
        {
            if (config.Action == HandlerAction.ModifyLinkedItemLabel)
            {
                var item = db.LinkedItems.Local.Single(x => x.Id == context.Payload.TargetId);
                item.Label = "domain-changed-by-handler";
                return ValueTask.CompletedTask;
            }

            var target = db.Targets.Local.Single(x => x.Id == context.Payload.TargetId);
            state.ObservedConcurrencyStamp = target.ConcurrencyStamp;

            switch (config.Action)
            {
                case HandlerAction.ModifyTarget:
                    target.Name = "updated-by-handler";
                    break;
                case HandlerAction.SoftDeleteTarget:
                    target.IsDeleted = true;
                    break;
                case HandlerAction.RestoreTarget:
                    target.IsDeleted = false;
                    break;
                case HandlerAction.RemoveTarget:
                    db.Remove(target);
                    break;
            }

            return ValueTask.CompletedTask;
        }
    }

    private sealed class LinkedItemLifecycleHandler<TEvent>(List<(Type EventType, Guid EntityId)> events)
        : IDomainEventHandler<TEvent>
        where TEvent : EntityEventData<LinkedItemEntity>
    {
        public ValueTask HandleAsync(EventContext<TEvent> context, CancellationToken cancellationToken = default)
        {
            events.Add((typeof(TEvent), context.Payload.Entity.Id));
            return ValueTask.CompletedTask;
        }
    }

    private sealed class TargetLifecycleHandler<TEvent>(
        MutationDbContext db,
        List<(Type EventType, Guid EntityId)> events,
        HandlerConfig config
    ) : IDomainEventHandler<TEvent>
        where TEvent : EntityEventData<TargetEntity>
    {
        public ValueTask HandleAsync(EventContext<TEvent> context, CancellationToken cancellationToken = default)
        {
            var entity = context.Payload.Entity;
            events.Add((typeof(TEvent), entity.Id));

            if (config.RestoreToModifiedOnDelete && typeof(TEvent) == typeof(EntityDeletedEventData<TargetEntity>))
            {
                db.Entry(entity).State = EntityState.Modified;
                entity.Name = "flipped-back-to-modified";
            }

            return ValueTask.CompletedTask;
        }
    }

    private sealed class RecordingProcessor(List<(Guid EntityId, EntityState State)> calls)
        : IHeadlessSaveEntryProcessor
    {
        public void Process(EntityEntry entry, HeadlessSaveEntryContext context)
        {
            if (
                entry.Entity is TargetEntity target
                && entry.State is EntityState.Added or EntityState.Modified or EntityState.Deleted
            )
            {
                calls.Add((target.Id, entry.State));
            }
        }
    }

    private sealed class RecordingAuditStore : IAuditLogStore
    {
        public List<AuditLogEntryData> Saved { get; } = [];

        public bool AddsToSavingContext => false;

        public IReadOnlyList<IAuditLogStoreEntry> Save(IReadOnlyList<AuditLogEntryData> entries, object savingContext)
        {
            Saved.AddRange(entries);
            return [];
        }

        public Task<IReadOnlyList<IAuditLogStoreEntry>> SaveAsync(
            IReadOnlyList<AuditLogEntryData> entries,
            object savingContext,
            CancellationToken cancellationToken = default
        )
        {
            Saved.AddRange(entries);
            return Task.FromResult<IReadOnlyList<IAuditLogStoreEntry>>([]);
        }
    }

    private sealed class Harness : IAsyncDisposable
    {
        private readonly SqliteConnection _connection = new("Data Source=:memory:");
        private readonly List<AsyncServiceScope> _scopes = [];
        private readonly HandlerState _handlerState = new();
        private ServiceProvider _provider = null!;

        public FakeTimeProvider TimeProvider { get; } = new(_InitialTime);

        public ICurrentUser CurrentUser { get; } = Substitute.For<ICurrentUser>();

        public List<(Type EventType, Guid EntityId)> LifecycleEvents { get; } = [];

        public List<(Guid EntityId, EntityState State)> CustomProcessorCalls { get; } = [];

        public RecordingAuditStore AuditStore { get; } = new();

        public string? ObservedConcurrencyStampInHandler => _handlerState.ObservedConcurrencyStamp;

        public IUnitOfWorkFactory UnitOfWorkFactory => _provider.GetRequiredService<IUnitOfWorkFactory>();

        public static async Task<Harness> CreateAsync(HandlerAction action, bool restoreToModifiedOnDelete = false)
        {
            var harness = new Harness();
            harness.CurrentUser.UserId.Returns((UserId)"creator-1");
            await harness._connection.OpenAsync(AbortToken);

            var services = new ServiceCollection();
            services.AddLogging();
            services.AddSingleton<TimeProvider>(harness.TimeProvider);
            services.AddSingleton(harness.CurrentUser);
            services.AddSingleton(new HandlerConfig(action, restoreToModifiedOnDelete));
            services.AddSingleton(harness._handlerState);
            services.AddSingleton(harness.LifecycleEvents);
            services.AddSingleton(harness.CustomProcessorCalls);
            services.AddSingleton<IAuditLogStore>(harness.AuditStore);
            services.Configure<AuditLogOptions>(options =>
            {
                options.IsEnabled = true;
                options.AuditByDefault = false;
            });

            services
                .AddHeadlessDbContext<MutationDbContext>(
                    options => options.UseSqlite(harness._connection),
                    headless => headless.AddSaveEntryProcessor<RecordingProcessor>(ServiceLifetime.Singleton)
                )
                .AddDomainEvents();

            services.AddDomainEventHandler<TriggerFired, TriggerHandler>();
            services.AddDomainEventHandler<
                EntityUpdatedEventData<TargetEntity>,
                TargetLifecycleHandler<EntityUpdatedEventData<TargetEntity>>
            >();
            services.AddDomainEventHandler<
                EntityDeletedEventData<TargetEntity>,
                TargetLifecycleHandler<EntityDeletedEventData<TargetEntity>>
            >();
            services.AddDomainEventHandler<
                EntityChangedEventData<TargetEntity>,
                TargetLifecycleHandler<EntityChangedEventData<TargetEntity>>
            >();
            services.AddDomainEventHandler<
                EntityUpdatedEventData<LinkedItemEntity>,
                LinkedItemLifecycleHandler<EntityUpdatedEventData<LinkedItemEntity>>
            >();
            services.AddDomainEventHandler<
                EntityChangedEventData<LinkedItemEntity>,
                LinkedItemLifecycleHandler<EntityChangedEventData<LinkedItemEntity>>
            >();

            harness._provider = services.BuildServiceProvider();
            await harness.CreateContext().Database.EnsureCreatedAsync(AbortToken);

            return harness;
        }

        public MutationDbContext CreateContext()
        {
            var scope = _provider.CreateAsyncScope();
            _scopes.Add(scope);
            return scope.ServiceProvider.GetRequiredService<MutationDbContext>();
        }

        public async Task<(Guid TriggerId, Guid TargetId, Guid UntouchedId, string InitialStamp)> SeedAsync()
        {
            var db = CreateContext();
            var trigger = new TriggerEntity { Id = Guid.CreateVersion7(), Title = "initial" };
            var target = new TargetEntity { Id = Guid.CreateVersion7(), Name = "initial" };
            var untouched = new TargetEntity { Id = Guid.CreateVersion7(), Name = "untouched" };
            db.AddRange(trigger, target, untouched);
            await db.SaveChangesAsync(AbortToken);
            return (trigger.Id, target.Id, untouched.Id, target.ConcurrencyStamp);
        }

        public async Task<(Guid Trigger1Id, Guid Trigger2Id, Guid ItemId)> SeedLinkedItemAsync()
        {
            var db = CreateContext();
            var trigger1 = new TriggerEntity { Id = Guid.CreateVersion7(), Title = "t1" };
            var trigger2 = new TriggerEntity { Id = Guid.CreateVersion7(), Title = "t2" };
            var item = new LinkedItemEntity
            {
                Id = Guid.CreateVersion7(),
                TriggerId = trigger1.Id,
                Label = "initial",
            };
            db.AddRange(trigger1, trigger2, item);
            await db.SaveChangesAsync(AbortToken);
            return (trigger1.Id, trigger2.Id, item.Id);
        }

        public void ResetEvidence()
        {
            _handlerState.ObservedConcurrencyStamp = null;
            LifecycleEvents.Clear();
            CustomProcessorCalls.Clear();
            AuditStore.Saved.Clear();
        }

        public async Task RunAndSaveAsync(
            bool synchronous,
            bool withUnitOfWork,
            Func<MutationDbContext, CancellationToken, Task> mutate
        )
        {
            var db = CreateContext();
            if (withUnitOfWork)
            {
                await UnitOfWorkFactory.RunAsync(
                    db,
                    async (_, ct) =>
                    {
                        await mutate(db, ct);
                        if (synchronous)
                        {
                            db.SaveChanges();
                        }
                        else
                        {
                            await db.SaveChangesAsync(ct);
                        }
                    },
                    AbortToken
                );
                return;
            }

            await mutate(db, AbortToken);
            if (synchronous)
            {
                db.SaveChanges();
            }
            else
            {
                await db.SaveChangesAsync(AbortToken);
            }
        }

        public async Task SaveAsync(MutationDbContext db, bool synchronous, bool withUnitOfWork)
        {
            if (withUnitOfWork)
            {
                throw new InvalidOperationException("Use RunAndSaveAsync when running inside a unit of work.");
            }

            _ = synchronous ? db.SaveChanges() : await db.SaveChangesAsync(AbortToken);
        }

        public async ValueTask DisposeAsync()
        {
            foreach (var scope in _scopes)
            {
                await scope.DisposeAsync();
            }

            await _provider.DisposeAsync();
            await _connection.DisposeAsync();
        }
    }
}
