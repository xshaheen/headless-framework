using Headless.Context;
using Headless.Domain;
using Headless.EntityFramework;
using Headless.Testing.Order;
using Headless.Testing.Tests;
using Headless.UnitOfWork;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.Extensions.DependencyInjection;
using Tests.Fixture;
using UserId = Headless.Primitives.UserId;

namespace Tests;

[TestCaseOrderer(typeof(AlphaTestsOrderer))]
[Collection<HeadlessDbContextTestFixture>]
public sealed class HeadlessDbContextTests(HeadlessDbContextTestFixture fixture) : TestBase
{
    public override async ValueTask InitializeAsync()
    {
        await base.InitializeAsync();
        await using var scope = fixture.ServiceProvider.CreateAsyncScope();
        await using var db = scope.ServiceProvider.GetRequiredService<TestHeadlessDbContext>();
        await db.Tests.IgnoreQueryFilters().ExecuteDeleteAsync(AbortToken);
        await db.Basics.ExecuteDeleteAsync(AbortToken);
        await db.LongKeyed.ExecuteDeleteAsync(AbortToken);
    }

    [Fact]
    public async Task should_not_publish_messages_when_save_changes_without_emitters()
    {
        // given
        await using var scope = fixture.ServiceProvider.CreateAsyncScope();
        await using var db = scope.ServiceProvider.GetRequiredService<TestHeadlessDbContext>();

        var entity = new BasicEntity { Name = "no-op" };
        db.Basics.Add(entity);

        // when
        await db.SaveChangesAsync(AbortToken);

        // then
        var basicCount = await db.Basics.CountAsync(AbortToken);
        basicCount.Should().Be(1);
        db.EmittedLocalMessages.Should().BeEmpty();
        db.EmittedDistributedMessages.Should().BeEmpty();
    }

    // Add

    [Fact]
    public async Task should_set_guid_id_create_audit_and_concurrency_stamp_and_emit_local_messages_when_save_changes_add()
    {
        // given
        await using var scope = fixture.ServiceProvider.CreateAsyncScope();
        await using var db = scope.ServiceProvider.GetRequiredService<TestHeadlessDbContext>();

        var entity = new TestEntity { Name = "created", TenantId = "T1" };

        db.Tests.Add(entity);

        // when
        await db.SaveChangesAsync(AbortToken);

        // then
        entity.Id.Should().NotBe(Guid.Empty);
        entity.CreatedAt.Should().Be(fixture.Now);
        entity.CreatedById.Should().Be(fixture.UserId);
        entity.ConcurrencyStamp.Should().NotBeNullOrEmpty();
        entity.UpdatedAt.Should().BeNull();
        entity.UpdatedById.Should().BeNull();
        entity.IsDeleted.Should().BeFalse();
        entity.DeletedAt.Should().BeNull();
        entity.DeletedById.Should().BeNull();

        // Local domain events: Created + Changed
        db.EmittedLocalMessages.Should().HaveCount(2);
        var createdMessage = db.EmittedLocalMessages.OfType<EntityCreatedEventData<TestEntity>>().Single();
        createdMessage.Entity.Should().Be(entity);
        var changedMessage = db.EmittedLocalMessages.OfType<EntityChangedEventData<TestEntity>>().Single();
        changedMessage.Entity.Should().Be(entity);
    }

    [Fact]
    public async Task should_commit_null_creator_for_entity_stamped_as_none_and_stamp_user_for_others_when_unit_of_work_commits()
    {
        // given
        await using var scope = fixture.ServiceProvider.CreateAsyncScope();
        await using var db = scope.ServiceProvider.GetRequiredService<TestHeadlessDbContext>();
        var unitOfWorkFactory = scope.ServiceProvider.GetRequiredService<IUnitOfWorkFactory>();
        var imported = new TestEntity { Name = "imported", TenantId = "T1" };
        var authored = new TestEntity { Name = "authored", TenantId = "T1" };

        // when
        await unitOfWorkFactory.RunAsync(
            db,
            async (_, ct) =>
            {
                db.Tests.Add(imported).StampAs(StampActor.None);
                db.Tests.Add(authored);
                await db.SaveChangesAsync(ct);
            },
            cancellationToken: AbortToken
        );

        // then
        await using var readScope = fixture.ServiceProvider.CreateAsyncScope();
        await using var readDb = readScope.ServiceProvider.GetRequiredService<TestHeadlessDbContext>();
        var rows = await readDb
            .Tests.IgnoreQueryFilters()
            .AsNoTracking()
            .ToDictionaryAsync(x => x.Name, StringComparer.Ordinal, AbortToken);
        rows["imported"].CreatedById.Should().BeNull();
        // PostgreSQL keeps microseconds, so the stored time drops the clock's last tick.
        rows["imported"].CreatedAt.Should().BeCloseTo(fixture.Now, TimeSpan.FromMilliseconds(1));
        rows["authored"].CreatedById.Should().Be(fixture.UserId);
    }

    [Fact]
    public async Task should_commit_null_creators_when_unit_of_work_runs_inside_a_stamp_actor_scope()
    {
        // given
        await using var scope = fixture.ServiceProvider.CreateAsyncScope();
        await using var db = scope.ServiceProvider.GetRequiredService<TestHeadlessDbContext>();
        var unitOfWorkFactory = scope.ServiceProvider.GetRequiredService<IUnitOfWorkFactory>();
        var stampActor = scope.ServiceProvider.GetRequiredService<ICurrentStampActor>();

        // when
        using (stampActor.Change(StampActor.None))
        {
            await unitOfWorkFactory.RunAsync(
                db,
                async (_, ct) =>
                {
                    db.Tests.Add(new TestEntity { Name = "imported-1", TenantId = "T1" });
                    db.Tests.Add(new TestEntity { Name = "imported-2", TenantId = "T1" });
                    await db.SaveChangesAsync(ct);
                },
                cancellationToken: AbortToken
            );
        }

        db.ChangeTracker.Clear();
        await unitOfWorkFactory.RunAsync(
            db,
            async (_, ct) =>
            {
                db.Tests.Add(new TestEntity { Name = "authored", TenantId = "T1" });
                await db.SaveChangesAsync(ct);
            },
            cancellationToken: AbortToken
        );

        // then
        await using var readScope = fixture.ServiceProvider.CreateAsyncScope();
        await using var readDb = readScope.ServiceProvider.GetRequiredService<TestHeadlessDbContext>();
        var rows = await readDb
            .Tests.IgnoreQueryFilters()
            .AsNoTracking()
            .ToDictionaryAsync(x => x.Name, StringComparer.Ordinal, AbortToken);
        rows["imported-1"].CreatedById.Should().BeNull();
        rows["imported-2"].CreatedById.Should().BeNull();
        rows["imported-1"].CreatedAt.Should().BeCloseTo(fixture.Now, TimeSpan.FromMilliseconds(1));
        rows["authored"].CreatedById.Should().Be(fixture.UserId, "the scope ended before this unit ran");
    }

    public static TheoryData<string> ActorChanges => ["update", "delete", "restore"];

    [Theory]
    [MemberData(nameof(ActorChanges))]
    public async Task should_commit_null_actor_once_when_entry_stamped_as_none_in_unit_of_work(string change)
    {
        // given
        await using var scope = fixture.ServiceProvider.CreateAsyncScope();
        await using var db = scope.ServiceProvider.GetRequiredService<TestHeadlessDbContext>();
        var unitOfWorkFactory = scope.ServiceProvider.GetRequiredService<IUnitOfWorkFactory>();
        var id = await _SeedForChangeAsync(change);

        // when
        var entity = await unitOfWorkFactory.RunAsync(
            db,
            async (_, ct) =>
            {
                var tracked = await db.Tests.IgnoreQueryFilters().SingleAsync(x => x.Id == id, ct);
                _ApplyChange(db, tracked, change, stampAsNone: true);
                await db.SaveChangesAsync(ct);

                return tracked;
            },
            cancellationToken: AbortToken
        );
        var skipped = await _ReadAsync(id);

        // Saved through the same tracked entry, which is what carried the override.
        await _ApplyNextChangeAsync(db, entity, change, AbortToken);
        var next = await _ReadAsync(id);

        // then
        _ActorOf(skipped, change).Should().BeNull();
        _TimestampOf(skipped, change).Should().NotBeNull("the timestamp is stamped as usual");
        _ActorOf(next, change).Should().Be(fixture.UserId, "the committed save ended the override");
    }

    [Theory]
    [MemberData(nameof(ActorChanges))]
    public async Task should_keep_null_actor_on_resave_when_entry_stamped_as_none_save_failed_in_unit_of_work(
        string change
    )
    {
        // given
        await using var scope = fixture.ServiceProvider.CreateAsyncScope();
        await using var db = scope.ServiceProvider.GetRequiredService<TestHeadlessDbContext>();
        var unitOfWorkFactory = scope.ServiceProvider.GetRequiredService<IUnitOfWorkFactory>();
        var id = await _SeedForChangeAsync(change);

        // when
        await unitOfWorkFactory.RunAsync(
            db,
            async (_, ct) =>
            {
                var entity = await db.Tests.IgnoreQueryFilters().SingleAsync(x => x.Id == id, ct);

                // Another writer moves the row on after the read, so the tracked concurrency stamp is stale and the
                // first save conflicts after the audit stamps ran, without aborting the PostgreSQL transaction.
                await using (var otherScope = fixture.ServiceProvider.CreateAsyncScope())
                {
                    await using var other = otherScope.ServiceProvider.GetRequiredService<TestHeadlessDbContext>();
                    await other
                        .Tests.IgnoreQueryFilters()
                        .Where(x => x.Id == id)
                        .ExecuteUpdateAsync(x => x.SetProperty(e => e.ConcurrencyStamp, "moved-on"), ct);
                }

                _ApplyChange(db, entity, change, stampAsNone: true);
                var conflicted = async () => await db.SaveChangesAsync(ct);
                await conflicted.Should().ThrowAsync<DbUpdateConcurrencyException>();

                db.Entry(entity).Property(x => x.ConcurrencyStamp).OriginalValue = "moved-on";
                await db.SaveChangesAsync(ct);
            },
            cancellationToken: AbortToken
        );

        // then
        var saved = await _ReadAsync(id);
        _TimestampOf(saved, change).Should().NotBeNull();
        _ActorOf(saved, change).Should().BeNull("a failed save keeps the override for the retry");
    }

    private async Task<Guid> _SeedForChangeAsync(string change)
    {
        await using var scope = fixture.ServiceProvider.CreateAsyncScope();
        await using var db = scope.ServiceProvider.GetRequiredService<TestHeadlessDbContext>();
        var entity = new TestEntity { Name = "seeded", TenantId = "T1" };
        db.Tests.Add(entity);
        await db.SaveChangesAsync(AbortToken);

        if (string.Equals(change, "restore", StringComparison.Ordinal))
        {
            entity.MarkDeleted();
            await db.SaveChangesAsync(AbortToken);
        }

        return entity.Id;
    }

    private static void _ApplyChange(TestHeadlessDbContext db, TestEntity entity, string change, bool stampAsNone)
    {
        var entry = db.Entry(entity);

        switch (change)
        {
            case "update":
                entity.Name = "imported";
                break;
            case "delete":
                entity.MarkDeleted();
                break;
            case "restore":
                entry.Property(x => x.IsDeleted).CurrentValue = false;
                break;
        }

        if (stampAsNone)
        {
            entry.StampAs(StampActor.None);
        }
    }

    // The same kind of change once more, so the save stamps the same actor id again. A delete or restore first undoes
    // the previous one in its own save.
    private static async Task _ApplyNextChangeAsync(
        TestHeadlessDbContext db,
        TestEntity entity,
        string change,
        CancellationToken cancellationToken
    )
    {
        if (string.Equals(change, "update", StringComparison.Ordinal))
        {
            entity.Name = "edited";
            await db.SaveChangesAsync(cancellationToken);

            return;
        }

        var isDeleted = db.Entry(entity).Property(x => x.IsDeleted);
        isDeleted.CurrentValue = !isDeleted.CurrentValue;
        await db.SaveChangesAsync(cancellationToken);
        isDeleted.CurrentValue = !isDeleted.CurrentValue;
        await db.SaveChangesAsync(cancellationToken);
    }

    private async Task<TestEntity> _ReadAsync(Guid id)
    {
        await using var scope = fixture.ServiceProvider.CreateAsyncScope();
        await using var db = scope.ServiceProvider.GetRequiredService<TestHeadlessDbContext>();

        return await db.Tests.IgnoreQueryFilters().AsNoTracking().SingleAsync(x => x.Id == id, AbortToken);
    }

    private static UserId? _ActorOf(TestEntity entity, string change) =>
        change switch
        {
            "update" => entity.UpdatedById,
            "delete" => entity.DeletedById,
            _ => entity.RestoredById,
        };

    private static DateTimeOffset? _TimestampOf(TestEntity entity, string change) =>
        change switch
        {
            "update" => entity.UpdatedAt,
            "delete" => entity.DeletedAt,
            _ => entity.RestoredAt,
        };

    [Fact]
    public async Task should_stamp_guid_id_at_track_time_so_many_empty_keyed_entities_can_be_added_before_save_when_add()
    {
        // given
        await using var scope = fixture.ServiceProvider.CreateAsyncScope();
        await using var db = scope.ServiceProvider.GetRequiredService<TestHeadlessDbContext>();

        var a = new TestEntity { Name = "a", TenantId = "T1" };
        var b = new TestEntity { Name = "b", TenantId = "T1" };
        var c = new TestEntity { Name = "c", TenantId = "T1" };

        // when - EF Core's value generator produces the Guid as each entity transitions to Added, not at
        // SaveChanges. Adding several empty-keyed entities therefore does not collide in the identity map.
        db.Tests.Add(a);
        db.Tests.Add(b);
        db.Tests.Add(c);

        // then - each entity already carries a distinct, non-empty key before SaveChanges is ever called.
        a.Id.Should().NotBe(Guid.Empty);
        b.Id.Should().NotBe(Guid.Empty);
        c.Id.Should().NotBe(Guid.Empty);
        new[] { a.Id, b.Id, c.Id }.Distinct().Should().HaveCount(3);

        await db.SaveChangesAsync(AbortToken);

        var persisted = await db.Tests.IgnoreQueryFilters().CountAsync(AbortToken);
        persisted.Should().Be(3);
    }

    [Fact]
    public async Task should_not_stamp_long_id_at_track_time_when_add()
    {
        // given
        await using var scope = fixture.ServiceProvider.CreateAsyncScope();
        await using var db = scope.ServiceProvider.GetRequiredService<TestHeadlessDbContext>();

        var a = new LongKeyedEntity { Name = "a" };
        var b = new LongKeyedEntity { Name = "b" };

        // when - numeric keys are not owned by Headless; EF/database/provider configuration decides generation.
        db.LongKeyed.Add(a);
        db.LongKeyed.Add(b);

        // then - no framework value generator stamps long IDs at tracking time.
        a.Id.Should().Be(0);
        b.Id.Should().Be(0);

        await db.SaveChangesAsync(AbortToken);

        a.Id.Should().BePositive();
        b.Id.Should().BePositive();
        a.Id.Should().NotBe(b.Id);

        var persisted = await db.LongKeyed.CountAsync(AbortToken);
        persisted.Should().Be(2);
    }

    // Update

    [Fact]
    public async Task should_set_update_audit_and_update_concurrency_stamp_and_emit_updated_message_when_save_changes_update()
    {
        // given
        await using var scope = fixture.ServiceProvider.CreateAsyncScope();
        await using var db = scope.ServiceProvider.GetRequiredService<TestHeadlessDbContext>();

        var entity = new TestEntity { Name = "initial", TenantId = "T1" };
        db.Tests.Add(entity);
        await db.SaveChangesAsync(AbortToken);
        var oldStamp = entity.ConcurrencyStamp;
        db.EmittedLocalMessages.Clear();

        // when
        entity.Name = "updated";
        await db.SaveChangesAsync(AbortToken);

        // then
        entity.UpdatedAt.Should().Be(fixture.Now);
        entity.UpdatedById.Should().Be(fixture.UserId);
        entity.ConcurrencyStamp.Should().NotBeNullOrEmpty();
        entity.ConcurrencyStamp.Should().NotBe(oldStamp);

        // Local domain events: Updated + Changed
        db.EmittedLocalMessages.Should().HaveCount(2);
        var updatedMessage = db.EmittedLocalMessages.OfType<EntityUpdatedEventData<TestEntity>>().Single();
        updatedMessage.Entity.Should().Be(entity);
        var changedMessage = db.EmittedLocalMessages.OfType<EntityChangedEventData<TestEntity>>().Single();
        changedMessage.Entity.Should().Be(entity);
    }

    // Delete

    [Fact]
    public async Task should_set_delete_audit_and_emit_deleted_message_when_save_changes_soft_delete()
    {
        // given
        await using var scope = fixture.ServiceProvider.CreateAsyncScope();
        await using var db = scope.ServiceProvider.GetRequiredService<TestHeadlessDbContext>();

        var entity = new TestEntity { Name = "to-delete", TenantId = "T1" };
        db.Tests.Add(entity);
        await db.SaveChangesAsync(AbortToken);
        db.EmittedLocalMessages.Clear();

        // when
        entity.MarkDeleted();
        db.Update(entity);
        await db.SaveChangesAsync(AbortToken);

        // then
        entity.IsDeleted.Should().BeTrue();
        entity.DeletedAt.Should().Be(fixture.Now);
        entity.DeletedById.Should().Be(fixture.UserId);

        db.EmittedLocalMessages.Should().HaveCount(2);
        var updatedMessage = db.EmittedLocalMessages.OfType<EntityUpdatedEventData<TestEntity>>().Single();
        updatedMessage.Entity.Should().Be(entity);
        var changedMessage = db.EmittedLocalMessages.OfType<EntityChangedEventData<TestEntity>>().Single();
        changedMessage.Entity.Should().Be(entity);
    }

    // Publish messages

    [Fact]
    public async Task should_publish_within_existing_transaction_when_distributed_and_local_messages()
    {
        // given — the caller owns the transaction, so it enlists it in the scope's unit of work (observed mode):
        // integration events under a caller-owned transaction require the unit that owns that transaction.
        await using var scope = fixture.ServiceProvider.CreateAsyncScope();
        await using var db = scope.ServiceProvider.GetRequiredService<TestHeadlessDbContext>();
        var unitOfWorkFactory = scope.ServiceProvider.GetRequiredService<IUnitOfWorkFactory>();

        var entity = new TestEntity { Name = "with-msgs", TenantId = "T1" };
        entity.EmitIntegrationEvent(new TestDistributedMessage("hello"));
        db.Tests.Add(entity);

        await using var tx = await db.Database.BeginTransactionAsync(AbortToken);
        await using var unitOfWork = unitOfWorkFactory.Enlist(db, tx);

        // when
        await db.SaveChangesAsync(AbortToken);

        // then
        db.EmittedLocalMessages.Should().NotBeEmpty();
        db.EmittedDistributedMessages.Should().ContainSingle();
        db.EmittedDistributedMessages.Single().Should().BeOfType<TestDistributedMessage>();

        await tx.CommitAsync(AbortToken);
        await unitOfWork.CompleteAsync(AbortToken);
    }

    // IUnitOfWorkFactory.RunAsync(db, …)

    [Fact]
    public async Task should_commit_when_run_async_operation_succeeds()
    {
        await using var scope = fixture.ServiceProvider.CreateAsyncScope();
        await using var db = scope.ServiceProvider.GetRequiredService<TestHeadlessDbContext>();
        var unitOfWorkFactory = scope.ServiceProvider.GetRequiredService<IUnitOfWorkFactory>();

        await unitOfWorkFactory.RunAsync(
            db,
            async (_, ct) =>
            {
                await db.Set<BasicEntity>().AddAsync(new BasicEntity { Name = "in-tx" }, ct);
                await db.SaveChangesAsync(ct);
            },
            cancellationToken: AbortToken
        );

        (await db.Basics.CountAsync(AbortToken)).Should().Be(1);
    }

    [Fact]
    public async Task should_rollback_when_run_async_operation_throws()
    {
        await using var scope = fixture.ServiceProvider.CreateAsyncScope();
        await using var db = scope.ServiceProvider.GetRequiredService<TestHeadlessDbContext>();
        var unitOfWorkFactory = scope.ServiceProvider.GetRequiredService<IUnitOfWorkFactory>();

        var act = async () =>
            await unitOfWorkFactory.RunAsync(
                db,
                async (_, ct) =>
                {
                    await db.Set<BasicEntity>().AddAsync(new BasicEntity { Name = "rolled" }, ct);
                    await db.SaveChangesAsync(ct);
                    throw new InvalidOperationException("simulated failure");
                },
                cancellationToken: AbortToken
            );

        await act.Should().ThrowAsync<InvalidOperationException>();
        (await db.Basics.CountAsync(AbortToken)).Should().Be(0);
    }

    [Fact]
    public async Task should_return_operation_result_when_run_async()
    {
        await using var scope = fixture.ServiceProvider.CreateAsyncScope();
        await using var db = scope.ServiceProvider.GetRequiredService<TestHeadlessDbContext>();
        var unitOfWorkFactory = scope.ServiceProvider.GetRequiredService<IUnitOfWorkFactory>();

        var result = await unitOfWorkFactory.RunAsync(
            db,
            async (_, ct) =>
            {
                await db.Set<BasicEntity>().AddAsync(new BasicEntity { Name = "result" }, ct);
                return await db.SaveChangesAsync(ct);
            },
            cancellationToken: AbortToken
        );

        result.Should().Be(1);
        (await db.Basics.CountAsync(AbortToken)).Should().Be(1);
    }

    [Fact]
    public async Task should_run_the_operation_inside_a_unit_of_work_when_run_async()
    {
        await using var scope = fixture.ServiceProvider.CreateAsyncScope();
        await using var db = scope.ServiceProvider.GetRequiredService<TestHeadlessDbContext>();
        var unitOfWorkFactory = scope.ServiceProvider.GetRequiredService<IUnitOfWorkFactory>();
        var drained = 0;

        await unitOfWorkFactory.RunAsync(
            db,
            async (unitOfWork, ct) =>
            {
                unitOfWork.Should().BeSameAs(db.UnitOfWork(), "the unit is bound to the context for the block");
                unitOfWork.Resource!.IsOwned.Should().BeTrue();
                unitOfWork.OnCompleted(() =>
                {
                    drained++;
                    return ValueTask.CompletedTask;
                });

                await db.Set<BasicEntity>().AddAsync(new BasicEntity { Name = "in-uow" }, ct);
                await db.SaveChangesAsync(ct);
                drained.Should().Be(0, "nothing drains before the commit");
            },
            cancellationToken: AbortToken
        );

        drained.Should().Be(1);
        db.UnitOfWork().Should().BeNull("the binding evicts the completed unit");
        (await db.Basics.CountAsync(AbortToken)).Should().Be(1);
    }

    [Fact]
    public async Task should_not_invoke_transaction_operation_when_cancellation_is_already_requested()
    {
        await using var scope = fixture.ServiceProvider.CreateAsyncScope();
        await using var db = scope.ServiceProvider.GetRequiredService<TestHeadlessDbContext>();
        var unitOfWorkFactory = scope.ServiceProvider.GetRequiredService<IUnitOfWorkFactory>();
        var cancellationToken = new CancellationToken(canceled: true);
        var invoked = false;

        Func<Task> action = async () =>
            await unitOfWorkFactory.RunAsync(
                db,
                (_, _) =>
                {
                    invoked = true;
                    return Task.CompletedTask;
                },
                cancellationToken: cancellationToken
            );

        await action.Should().ThrowAsync<OperationCanceledException>();
        invoked.Should().BeFalse();
    }

    // Global filters

    [Fact]
    public async Task should_filter_by_tenant_and_delete_flags_and_can_be_disabled_when_global_filters()
    {
        // given
        await using var scope = fixture.ServiceProvider.CreateAsyncScope();
        await using var db = scope.ServiceProvider.GetRequiredService<TestHeadlessDbContext>();

        var a = new TestEntity { Name = "a", TenantId = "TENANT-1" };
        var b = new TestEntity { Name = "b", TenantId = "TENANT-2" };
        var c = new TestEntity { Name = "c", TenantId = "TENANT-1" };
        var e = new TestEntity { Name = "e", TenantId = null };
        await db.Tests.AddRangeAsync(a, b, c, e);
        await db.SaveChangesAsync(AbortToken);

        // soft delete c
        c.MarkDeleted();
        db.Update(c);
        await db.SaveChangesAsync(AbortToken);

        // when/then: default filters on
        using (fixture.CurrentTenant.Change(null))
        {
            var items = await db.Tests.Select(x => x.Name).ToArrayAsync(AbortToken);
            items.Should().BeEquivalentTo("e");
        }

        using (fixture.CurrentTenant.Change("TENANT-1"))
        {
            var items = await db.Tests.Select(x => x.Name).ToArrayAsync(AbortToken);
            items.Should().BeEquivalentTo("a");
        }

        using (fixture.CurrentTenant.Change(null))
        {
            var items = await db.Tests.Select(x => x.Name).ToArrayAsync(AbortToken);
            items.Should().BeEquivalentTo("e");
        }

        using (fixture.CurrentTenant.Change("TENANT-2"))
        {
            var items = await db.Tests.Select(x => x.Name).ToArrayAsync(AbortToken);
            items.Should().BeEquivalentTo("b");
        }

        // Allow deleted, Current tenant is <null>
        {
            var items = await db.Tests.IgnoreNotDeletedFilter().Select(x => x.Name).ToArrayAsync(AbortToken);
            items.Should().BeEquivalentTo("e");
        }

        // Allow deleted, Current tenant is TENANT-1
        using (fixture.CurrentTenant.Change("TENANT-1"))
        {
            var items = await db.Tests.IgnoreNotDeletedFilter().Select(x => x.Name).ToArrayAsync(AbortToken);
            items.Should().BeEquivalentTo("a", "c");
        }

        {
            var items = await db.Tests.IgnoreMultiTenancyFilter().Select(x => x.Name).ToArrayAsync(AbortToken);
            items.Should().BeEquivalentTo("a", "b", "e");
        }

        // disable all -> all visible
        {
            var items = await db
                .Tests.IgnoreMultiTenancyFilter()
                .IgnoreNotDeletedFilter()
                .Select(x => x.Name)
                .ToArrayAsync(AbortToken);

            items.Should().BeEquivalentTo("a", "b", "c", "e");
        }
    }
}
