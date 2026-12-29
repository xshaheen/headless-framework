// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Context;
using Headless.Domain;
using Headless.EntityFramework;
using Headless.Primitives;
using Headless.Testing;
using Headless.Testing.Tests;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;

namespace Tests;

// ReSharper disable EntityFramework.ModelValidation.UnlimitedStringLength
public sealed class AuditedBaseStampingTests : TestBase
{
    private static readonly DateTimeOffset _Start = new(2026, 3, 1, 9, 0, 0, TimeSpan.Zero);

    private readonly FakeTimeProvider _clock = new(_Start);
    private static readonly UserId _ServiceUserId = new("import-service");

    private readonly TestCurrentUser _currentUser = new() { UserId = new("user-1"), IsAuthenticated = true };

    public static TheoryData<string> Rows =>
        [nameof(AuditedNote), nameof(AuditedLedger), nameof(DeletableNote), nameof(DeletableLedger)];

    public static TheoryData<string> DeletableRows => [nameof(DeletableNote), nameof(DeletableLedger)];

    [Theory]
    [MemberData(nameof(Rows))]
    public async Task should_stamp_create_audit_when_audited_base_added(string kind)
    {
        // given
        await using var harness = await _CreateHarnessAsync<AuditedDbContext>();
        await using var db = harness.CreateContext();
        var entity = _Create(kind);
        db.Add(entity);

        // when
        await db.SaveChangesAsync(AbortToken);

        // then
        var saved = await harness.ReloadAsync(entity);
        saved.CreatedAt.Should().Be(_Start);
        saved.CreatedById.Should().Be(_currentUser.UserId);
        saved.UpdatedAt.Should().BeNull();
        saved.UpdatedById.Should().BeNull();
    }

    [Theory]
    [MemberData(nameof(Rows))]
    public async Task should_leave_creator_null_and_stamp_created_at_when_entry_stamped_as_none(string kind)
    {
        // given
        await using var harness = await _CreateHarnessAsync<AuditedDbContext>();
        await using var db = harness.CreateContext();
        var imported = _Create(kind);
        var authored = _Create(kind);
        db.Add(imported).StampAs(StampActor.None);
        db.Add(authored);

        // when
        await db.SaveChangesAsync(AbortToken);

        // then
        var savedImported = await harness.ReloadAsync(imported);
        savedImported.CreatedAt.Should().Be(_Start);
        savedImported.CreatedById.Should().BeNull();
        var savedAuthored = await harness.ReloadAsync(authored);
        savedAuthored
            .CreatedById.Should()
            .Be(_currentUser.UserId, "the override leaves other entities of the save alone");
    }

    [Fact]
    public async Task should_record_the_given_actor_when_entry_stamped_as_a_service_account()
    {
        // given
        await using var harness = await _CreateHarnessAsync<AuditedDbContext>();
        await using var db = harness.CreateContext();
        var entity = new AuditedNote { Id = Guid.CreateVersion7(), Name = "note" };
        db.Add(entity).StampAs(new StampActor(_ServiceUserId, AccountId: null));

        // when
        await db.SaveChangesAsync(AbortToken);
        _clock.Advance(TimeSpan.FromMinutes(5));
        entity.Rename("synced");
        db.Entry(entity).StampAs(new StampActor(_ServiceUserId, AccountId: null));
        await db.SaveChangesAsync(AbortToken);

        // then
        var saved = await harness.ReloadAsync(entity);
        saved.CreatedById.Should().Be(_ServiceUserId);
        saved.UpdatedById.Should().Be(_ServiceUserId);
        saved.UpdatedAt.Should().Be(_Start.AddMinutes(5));
    }

    [Fact]
    public async Task should_keep_explicit_creator_when_entry_stamped_as_none()
    {
        // given
        await using var harness = await _CreateHarnessAsync<AuditedDbContext>();
        await using var db = harness.CreateContext();
        var entity = new AuditedNote { Id = Guid.CreateVersion7(), Name = "note" };
        var entry = db.Add(entity).StampAs(StampActor.None);
        entry.Property(x => x.CreatedById).CurrentValue = (UserId)"importer-of-record";

        // when
        await db.SaveChangesAsync(AbortToken);

        // then
        var saved = await harness.ReloadAsync(entity);
        saved.CreatedById.Should().Be((UserId)"importer-of-record");
    }

    [Fact]
    public async Task should_stamp_the_signed_in_user_again_after_the_save_that_used_the_entry_override()
    {
        // given
        await using var harness = await _CreateHarnessAsync<AuditedDbContext>();
        await using var db = harness.CreateContext();
        var entity = new AuditedNote { Id = Guid.CreateVersion7(), Name = "note" };
        db.Add(entity).StampAs(StampActor.None);
        await db.SaveChangesAsync(AbortToken);
        _clock.Advance(TimeSpan.FromMinutes(5));

        // when
        entity.Rename("renamed");
        await db.SaveChangesAsync(AbortToken);

        // then
        var saved = await harness.ReloadAsync(entity);
        saved.CreatedById.Should().BeNull();
        saved.UpdatedById.Should().Be(_currentUser.UserId, "the override ended with the insert that used it");
    }

    [Fact]
    public async Task should_keep_the_entry_override_until_a_save_that_includes_it_succeeds()
    {
        // given
        await using var harness = await _CreateHarnessAsync<AuditedDbContext>();
        await using var db = harness.CreateContext();
        var entity = new AuditedNote { Id = Guid.CreateVersion7(), Name = "note" };
        db.Add(entity);
        await db.SaveChangesAsync(AbortToken);
        entity.Name = null!; // violates NOT NULL, so the save fails after the stamps ran
        db.Entry(entity).StampAs(StampActor.None);
        var failed = async () => await db.SaveChangesAsync(AbortToken);
        await failed.Should().ThrowAsync<DbUpdateException>();

        // when
        entity.Rename("fixed");
        await db.SaveChangesAsync(AbortToken);

        // then
        var saved = await harness.ReloadAsync(entity);
        saved.Name.Should().Be("fixed");
        saved.UpdatedById.Should().BeNull("the failed save kept the override for the retry");

        // and the successful retry ended it
        entity.Rename("edited");
        await db.SaveChangesAsync(AbortToken);
        var edited = await harness.ReloadAsync(entity);
        edited.UpdatedById.Should().Be(_currentUser.UserId);
    }

    [Fact]
    public async Task should_keep_the_entry_override_while_the_entry_is_not_saved()
    {
        // given
        await using var harness = await _CreateHarnessAsync<AuditedDbContext>();
        await using var db = harness.CreateContext();
        var entity = new AuditedNote { Id = Guid.CreateVersion7(), Name = "note" };
        db.Add(entity);
        await db.SaveChangesAsync(AbortToken);
        db.Entry(entity).StampAs(StampActor.None);
        db.Add(new AuditedNote { Id = Guid.CreateVersion7(), Name = "other" });
        await db.SaveChangesAsync(AbortToken);

        // when
        entity.Rename("imported");
        await db.SaveChangesAsync(AbortToken);

        // then
        var saved = await harness.ReloadAsync(entity);
        saved.UpdatedById.Should().BeNull("a save that did not include the entry left its override in place");
    }

    [Theory]
    [MemberData(nameof(DeletableRows))]
    public async Task should_record_null_deleter_and_updater_when_entry_stamped_as_none_is_soft_deleted(string kind)
    {
        // given
        await using var harness = await _CreateHarnessAsync<AuditedDbContext>();
        await using var db = harness.CreateContext();
        var entity = (IDeletableRow)_Create(kind);
        db.Add(entity);
        await db.SaveChangesAsync(AbortToken);
        _clock.Advance(TimeSpan.FromMinutes(5));

        // when
        entity.SoftDelete();
        db.Entry(entity).StampAs(StampActor.None);
        await db.SaveChangesAsync(AbortToken);

        // then
        var saved = (IDeletableRow)await harness.ReloadAsync((IAuditedRow)entity);
        saved.DeletedAt.Should().Be(_Start.AddMinutes(5));
        saved.DeletedById.Should().BeNull();
        saved.UpdatedById.Should().BeNull("one override covers every actor id the save stamps");
        saved.CreatedById.Should().Be(_currentUser.UserId);
    }

    [Theory]
    [MemberData(nameof(DeletableRows))]
    public async Task should_record_null_restorer_when_entry_stamped_as_none_is_restored(string kind)
    {
        // given
        await using var harness = await _CreateHarnessAsync<AuditedDbContext>();
        await using var db = harness.CreateContext();
        var entity = (IDeletableRow)_Create(kind);
        db.Add(entity);
        await db.SaveChangesAsync(AbortToken);
        entity.SoftDelete();
        await db.SaveChangesAsync(AbortToken);
        _clock.Advance(TimeSpan.FromMinutes(5));

        // when
        entity.Undelete();
        db.Entry(entity).StampAs(StampActor.None);
        await db.SaveChangesAsync(AbortToken);

        // then
        var saved = (IDeletableRow)await harness.ReloadAsync((IAuditedRow)entity);
        saved.RestoredAt.Should().Be(_Start.AddMinutes(5));
        saved.RestoredById.Should().BeNull();
        saved.DeletedById.Should().Be(_currentUser.UserId, "the earlier delete keeps its own actor as history");
    }

    [Fact]
    public async Task should_consume_entry_override_on_added_save_even_when_entity_implements_only_update_audit()
    {
        // given — entity implements only IUpdateAudit<UserId>, not ICreateAudit
        await using var harness = await _CreateHarnessAsync<AuditedDbContext>();
        await using var db = harness.CreateContext();
        var entity = new UpdateOnlyNote { Id = Guid.CreateVersion7(), Name = "initial" };
        db.Add(entity).StampAs(StampActor.None);
        await db.SaveChangesAsync(AbortToken);
        _clock.Advance(TimeSpan.FromMinutes(5));

        // when — subsequent update has no StampAs override
        entity.Name = "updated";
        await db.SaveChangesAsync(AbortToken);

        // then — insert consumed the override, so the update stamps the signed-in user
        var saved = await harness.ReloadAsync(entity);
        saved.UpdatedById.Should().Be(_currentUser.UserId);
    }

    [Fact]
    public async Task should_consume_entry_override_on_hard_delete_and_keep_it_across_failed_saves()
    {
        // given — failed insert of UpdateOnlyNote must keep the override until the retry succeeds
        await using var harness = await _CreateHarnessAsync<AuditedDbContext>();
        await using var db = harness.CreateContext();
        var updateOnly = new UpdateOnlyNote { Id = Guid.CreateVersion7(), Name = null! };
        db.Add(updateOnly).StampAs(StampActor.None);

        var failedInsert = async () => await db.SaveChangesAsync(AbortToken);
        await failedInsert.Should().ThrowAsync<DbUpdateException>();

        // Retry the insert: now it succeeds and consumes the override
        updateOnly.Name = "inserted";
        await db.SaveChangesAsync(AbortToken);

        // Later update without StampAs uses the signed-in user, proving the retry consumed the override
        updateOnly.Name = "changed";
        await db.SaveChangesAsync(AbortToken);
        (await harness.ReloadAsync(updateOnly)).UpdatedById.Should().Be(_currentUser.UserId);

        // Hard-delete whose save fails must keep the override rather than consume it prematurely
        var note = new AuditedNote { Id = Guid.CreateVersion7(), Name = "deletable" };
        db.Add(note);
        await db.SaveChangesAsync(AbortToken);

        db.Remove(note).StampAs(StampActor.None);
        var failingSibling = new UpdateOnlyNote { Id = Guid.CreateVersion7(), Name = null! };
        db.Add(failingSibling);
        var failedDelete = async () => await db.SaveChangesAsync(AbortToken);
        await failedDelete.Should().ThrowAsync<DbUpdateException>();
        db.Entry(failingSibling).State = EntityState.Detached;

        // Switching the failed hard-delete to a modify proves the failed save kept the override
        db.Entry(note).State = EntityState.Unchanged;
        note.Rename("kept-override");
        await db.SaveChangesAsync(AbortToken);
        (await harness.ReloadAsync(note)).UpdatedById.Should().BeNull();

        // Hard-delete with StampAs must consume the override once the delete succeeds
        db.Remove(note).StampAs(StampActor.None);
        await db.SaveChangesAsync(AbortToken);

        // Re-inserting the same instance without StampAs must stamp the signed-in user, not the stale None override
        var readded = db.Add(note);
        readded.Property(x => x.CreatedById).CurrentValue = null;
        await db.SaveChangesAsync(AbortToken);

        (await harness.ReloadAsync(note)).CreatedById.Should().Be(_currentUser.UserId);

        // Modified save on an ICreateAudit-only entity also consumes the override
        var createOnly = new CreateOnlyNote { Id = Guid.CreateVersion7(), Name = "v1" };
        db.Add(createOnly);
        await db.SaveChangesAsync(AbortToken);

        createOnly.Name = "v2";
        db.Entry(createOnly).StampAs(StampActor.None);
        await db.SaveChangesAsync(AbortToken);

        // Hard-delete and re-add without StampAs proves the Modified save consumed the override
        db.Remove(createOnly);
        await db.SaveChangesAsync(AbortToken);

        var readdedCreateOnly = db.Add(createOnly);
        readdedCreateOnly.Property(x => x.CreatedById).CurrentValue = null;
        await db.SaveChangesAsync(AbortToken);

        (await harness.ReloadAsync(createOnly)).CreatedById.Should().Be(_currentUser.UserId);
    }

    [Fact]
    public void should_throw_when_entry_stamped_for_an_entity_without_actor_ids()
    {
        // given
        using var connection = new SqliteConnection("Data Source=:memory:");
        using var db = new ModelOnlyDbContext(
            new DbContextOptionsBuilder<ModelOnlyDbContext>().UseSqlite(connection).Options
        );
        var entry = db.Add(new UnauditedRow { Id = Guid.CreateVersion7() });

        // when
        var act = () => entry.StampAs(StampActor.None);

        // then
        act.Should().Throw<ArgumentException>().WithParameterName("entry");
    }

    [Fact]
    public async Task should_leave_creator_null_for_every_entity_type_when_stamp_actor_changed_to_none()
    {
        // given
        await using var harness = await _CreateHarnessAsync<AuditedDbContext>();
        await using var db = harness.CreateContext();
        var rows = new[]
        {
            _Create(nameof(AuditedNote)),
            _Create(nameof(AuditedLedger)),
            _Create(nameof(DeletableNote)),
            _Create(nameof(DeletableLedger)),
        };

        // when
        using (harness.StampActor.Change(StampActor.None))
        {
            db.AddRange(rows);
            await db.SaveChangesAsync(AbortToken);
        }

        // then
        foreach (var row in rows)
        {
            var saved = await harness.ReloadAsync(row);
            saved.CreatedAt.Should().Be(_Start);
            saved.CreatedById.Should().BeNull();
        }
    }

    [Fact]
    public async Task should_record_the_scope_actor_on_update_delete_and_restore()
    {
        // given
        await using var harness = await _CreateHarnessAsync<AuditedDbContext>();
        await using var db = harness.CreateContext();
        var entity = new DeletableNote { Id = Guid.CreateVersion7(), Name = "note" };
        db.Add(entity);
        await db.SaveChangesAsync(AbortToken);

        // when
        using (harness.StampActor.Change(new StampActor(_ServiceUserId, AccountId: null)))
        {
            entity.SoftDelete();
            await db.SaveChangesAsync(AbortToken);
            entity.Undelete();
            entity.Rename("restored");
            await db.SaveChangesAsync(AbortToken);
        }

        // then
        var saved = await harness.ReloadAsync(entity);
        saved.CreatedById.Should().Be(_currentUser.UserId);
        saved.DeletedById.Should().Be(_ServiceUserId);
        saved.RestoredById.Should().Be(_ServiceUserId);
        saved.UpdatedById.Should().Be(_ServiceUserId);
    }

    [Fact]
    public async Task should_stamp_the_signed_in_user_again_after_the_stamp_actor_scope_is_disposed()
    {
        // given
        await using var harness = await _CreateHarnessAsync<AuditedDbContext>();
        await using var db = harness.CreateContext();
        var imported = new AuditedNote { Id = Guid.CreateVersion7(), Name = "imported" };

        using (harness.StampActor.Change(StampActor.None))
        {
            db.Add(imported);
            await db.SaveChangesAsync(AbortToken);
        }

        // when
        var authored = new AuditedNote { Id = Guid.CreateVersion7(), Name = "authored" };
        db.Add(authored);
        await db.SaveChangesAsync(AbortToken);

        // then
        (await harness.ReloadAsync(imported)).CreatedById.Should().BeNull();
        (await harness.ReloadAsync(authored)).CreatedById.Should().Be(_currentUser.UserId);
    }

    [Fact]
    public async Task should_apply_the_stamp_actor_scope_to_a_save_on_another_context_in_the_same_flow()
    {
        // given
        await using var harness = await _CreateHarnessAsync<AuditedDbContext>();
        await using var first = harness.CreateContext();
        await using var second = harness.CreateContext();
        var a = new AuditedNote { Id = Guid.CreateVersion7(), Name = "a" };
        var b = new AuditedNote { Id = Guid.CreateVersion7(), Name = "b" };

        // when
        using (harness.StampActor.Change(StampActor.None))
        {
            first.Add(a);
            await first.SaveChangesAsync(AbortToken);
            second.Add(b);
            await second.SaveChangesAsync(AbortToken);
        }

        // then
        (await harness.ReloadAsync(a)).CreatedById.Should().BeNull();
        (await harness.ReloadAsync(b)).CreatedById.Should().BeNull();
    }

    [Fact]
    public async Task should_keep_an_explicit_creator_inside_the_stamp_actor_scope()
    {
        // given
        await using var harness = await _CreateHarnessAsync<AuditedDbContext>();
        await using var db = harness.CreateContext();
        var entity = new AuditedNote { Id = Guid.CreateVersion7(), Name = "note" };

        // when
        using (harness.StampActor.Change(StampActor.None))
        {
            var entry = db.Add(entity);
            entry.Property(x => x.CreatedById).CurrentValue = (UserId)"importer-of-record";
            await db.SaveChangesAsync(AbortToken);
        }

        // then
        (await harness.ReloadAsync(entity)).CreatedById.Should().Be((UserId)"importer-of-record");
    }

    [Fact]
    public async Task should_prefer_the_entry_override_over_the_stamp_actor_scope()
    {
        // given
        await using var harness = await _CreateHarnessAsync<AuditedDbContext>();
        await using var db = harness.CreateContext();
        var entity = new AuditedNote { Id = Guid.CreateVersion7(), Name = "note" };

        // when
        using (harness.StampActor.Change(StampActor.None))
        {
            db.Add(entity).StampAs(new StampActor(_ServiceUserId, AccountId: null));
            await db.SaveChangesAsync(AbortToken);
        }

        // then
        (await harness.ReloadAsync(entity)).CreatedById.Should().Be(_ServiceUserId);
    }

    [Fact]
    public async Task should_stamp_with_the_scope_open_when_the_save_runs_not_when_the_entity_was_added()
    {
        // given
        await using var harness = await _CreateHarnessAsync<AuditedDbContext>();
        await using var db = harness.CreateContext();
        var entity = new AuditedNote { Id = Guid.CreateVersion7(), Name = "note" };

        using (harness.StampActor.Change(StampActor.None))
        {
            db.Add(entity);
        }

        // when
        await db.SaveChangesAsync(AbortToken);

        // then
        (await harness.ReloadAsync(entity)).CreatedById.Should().Be(_currentUser.UserId);
    }

    [Theory]
    [MemberData(nameof(Rows))]
    public async Task should_stamp_latest_updater_when_audited_base_modified_by_successive_users(string kind)
    {
        // given
        await using var harness = await _CreateHarnessAsync<AuditedDbContext>();
        await using var db = harness.CreateContext();
        var entity = _Create(kind);
        db.Add(entity);
        await db.SaveChangesAsync(AbortToken);
        _clock.Advance(TimeSpan.FromMinutes(5));
        _currentUser.UserId = new("user-2");
        entity.Rename("first rename");
        await db.SaveChangesAsync(AbortToken);
        _clock.Advance(TimeSpan.FromMinutes(5));
        _currentUser.UserId = new("user-3");

        // when
        entity.Rename("second rename");
        await db.SaveChangesAsync(AbortToken);

        // then
        var saved = await harness.ReloadAsync(entity);
        saved.CreatedAt.Should().Be(_Start);
        saved.CreatedById.Should().Be((UserId)"user-1");
        saved.UpdatedAt.Should().Be(_Start.AddMinutes(10));
        saved.UpdatedById.Should().Be((UserId)"user-3");
    }

    [Fact]
    public async Task should_keep_explicit_update_audit_when_update_called()
    {
        // given
        await using var harness = await _CreateHarnessAsync<AuditedDbContext>();
        await using var db = harness.CreateContext();
        db.Add(new TestAccount { Id = new("user-1") });
        db.Add(new TestAccount { Id = new("owner") });
        var document = new AuditedDocument { Id = Guid.CreateVersion7(), Name = "doc" };
        db.Add(document);
        await db.SaveChangesAsync(AbortToken);
        var requestStartedAt = _Start.AddSeconds(30);
        _clock.Advance(TimeSpan.FromMinutes(5));

        // when
        document.Name = "renamed";
        document.Update(requestStartedAt, new UserId("owner"));
        await db.SaveChangesAsync(AbortToken);

        // then
        var saved = await harness.ReloadAsync(document);
        saved.UpdatedAt.Should().Be(requestStartedAt);
        saved.UpdatedById.Should().Be((UserId)"owner");
    }

    [Theory]
    [MemberData(nameof(Rows))]
    public async Task should_record_null_updater_when_audited_base_modified_anonymously(string kind)
    {
        // given
        await using var harness = await _CreateHarnessAsync<AuditedDbContext>();
        await using var db = harness.CreateContext();
        var entity = _Create(kind);
        db.Add(entity);
        await db.SaveChangesAsync(AbortToken);
        entity.Rename("renamed by user-1");
        await db.SaveChangesAsync(AbortToken);
        _clock.Advance(TimeSpan.FromMinutes(5));
        _SignOut();

        // when
        entity.Rename("renamed anonymously");
        await db.SaveChangesAsync(AbortToken);

        // then
        var saved = await harness.ReloadAsync(entity);
        saved.UpdatedAt.Should().Be(_Start.AddMinutes(5));
        saved.UpdatedById.Should().BeNull();
    }

    [Fact]
    public async Task should_clear_loaded_updater_navigation_when_navigation_base_modified_anonymously()
    {
        // given
        await using var harness = await _CreateHarnessAsync<AuditedDbContext>();
        await using var db = harness.CreateContext();
        var userA = new TestAccount { Id = new("user-1") };
        db.Add(userA);
        var document = new AuditedDocument { Id = Guid.CreateVersion7(), Name = "doc" };
        db.Add(document);
        await db.SaveChangesAsync(AbortToken);
        document.Update(_Start, userA.Id, userA);
        await db.SaveChangesAsync(AbortToken);
        _SignOut();

        // when
        document.Name = "renamed anonymously";
        await db.SaveChangesAsync(AbortToken);

        // then
        document.UpdatedById.Should().BeNull();
        document.UpdatedBy.Should().BeNull();
        var saved = await harness.ReloadAsync(document);
        saved.UpdatedById.Should().BeNull();
    }

    [Fact]
    public async Task should_keep_explicit_updater_when_update_called_anonymously()
    {
        // given
        await using var harness = await _CreateHarnessAsync<AuditedDbContext>();
        await using var db = harness.CreateContext();
        db.Add(new TestAccount { Id = new("user-1") });
        var owner = new TestAccount { Id = new("owner") };
        db.Add(owner);
        var document = new AuditedDocument { Id = Guid.CreateVersion7(), Name = "doc" };
        db.Add(document);
        await db.SaveChangesAsync(AbortToken);
        _SignOut();
        document.Update(_Start.AddMinutes(1), owner.Id, owner);
        await db.SaveChangesAsync(AbortToken);

        // when: the same actor updates again, so the id value itself does not change in this save
        document.Name = "renamed";
        document.Update(_Start.AddMinutes(2), owner.Id, owner);
        await db.SaveChangesAsync(AbortToken);

        // then
        document.UpdatedBy.Should().BeSameAs(owner);
        var saved = await harness.ReloadAsync(document);
        saved.UpdatedAt.Should().Be(_Start.AddMinutes(2));
        saved.UpdatedById.Should().Be((UserId)"owner");
    }

    [Theory]
    [MemberData(nameof(DeletableRows))]
    public async Task should_stamp_delete_audit_when_audited_base_soft_deleted(string kind)
    {
        // given
        await using var harness = await _CreateHarnessAsync<AuditedDbContext>();
        await using var db = harness.CreateContext();
        var entity = (IDeletableRow)_Create(kind);
        db.Add(entity);
        await db.SaveChangesAsync(AbortToken);
        _clock.Advance(TimeSpan.FromMinutes(5));

        // when
        entity.SoftDelete();
        await db.SaveChangesAsync(AbortToken);

        // then
        var saved = (IDeletableRow)await harness.ReloadAsync((IAuditedRow)entity);
        saved.IsDeleted.Should().BeTrue();
        saved.DeletedAt.Should().Be(_Start.AddMinutes(5));
        saved.DeletedById.Should().Be(_currentUser.UserId);
        saved.RestoredAt.Should().BeNull();
        saved.RestoredById.Should().BeNull();
    }

    [Theory]
    [MemberData(nameof(DeletableRows))]
    public async Task should_keep_deletion_and_stamp_restoration_when_audited_base_restored(string kind)
    {
        // given
        await using var harness = await _CreateHarnessAsync<AuditedDbContext>();
        await using var db = harness.CreateContext();
        var entity = (IDeletableRow)_Create(kind);
        db.Add(entity);
        await db.SaveChangesAsync(AbortToken);
        _clock.Advance(TimeSpan.FromMinutes(5));
        entity.SoftDelete();
        await db.SaveChangesAsync(AbortToken);
        _clock.Advance(TimeSpan.FromMinutes(5));
        _currentUser.UserId = new("user-2");

        // when
        entity.Undelete();
        await db.SaveChangesAsync(AbortToken);

        // then
        var saved = (IDeletableRow)await harness.ReloadAsync((IAuditedRow)entity);
        saved.IsDeleted.Should().BeFalse();
        saved.DeletedAt.Should().Be(_Start.AddMinutes(5));
        saved.DeletedById.Should().Be((UserId)"user-1");
        saved.RestoredAt.Should().Be(_Start.AddMinutes(10));
        saved.RestoredById.Should().Be((UserId)"user-2");
    }

    [Theory]
    [MemberData(nameof(DeletableRows))]
    public async Task should_replace_previous_deletion_when_audited_base_deleted_again(string kind)
    {
        // given
        await using var harness = await _CreateHarnessAsync<AuditedDbContext>();
        await using var db = harness.CreateContext();
        var entity = (IDeletableRow)_Create(kind);
        db.Add(entity);
        await db.SaveChangesAsync(AbortToken);
        entity.SoftDelete();
        await db.SaveChangesAsync(AbortToken);
        entity.Undelete();
        await db.SaveChangesAsync(AbortToken);
        _clock.Advance(TimeSpan.FromMinutes(5));
        _currentUser.UserId = new("user-3");

        // when
        entity.SoftDelete();
        await db.SaveChangesAsync(AbortToken);

        // then
        var saved = (IDeletableRow)await harness.ReloadAsync((IAuditedRow)entity);
        saved.IsDeleted.Should().BeTrue();
        saved.DeletedAt.Should().Be(_Start.AddMinutes(5));
        saved.DeletedById.Should().Be((UserId)"user-3");
        saved.RestoredAt.Should().Be(_Start);
        saved.RestoredById.Should().Be((UserId)"user-1");
    }

    [Theory]
    [MemberData(nameof(DeletableRows))]
    public async Task should_record_null_actor_when_audited_base_restored_and_redeleted_anonymously(string kind)
    {
        // given
        await using var harness = await _CreateHarnessAsync<AuditedDbContext>();
        await using var db = harness.CreateContext();
        var entity = (IDeletableRow)_Create(kind);
        db.Add(entity);
        await db.SaveChangesAsync(AbortToken);
        entity.SoftDelete();
        await db.SaveChangesAsync(AbortToken);
        _SignOut();

        // when
        entity.Undelete();
        await db.SaveChangesAsync(AbortToken);
        var restored = (IDeletableRow)await harness.ReloadAsync((IAuditedRow)entity);
        entity.SoftDelete();
        await db.SaveChangesAsync(AbortToken);
        var redeleted = (IDeletableRow)await harness.ReloadAsync((IAuditedRow)entity);

        // then
        restored.RestoredById.Should().BeNull();
        restored.DeletedById.Should().Be((UserId)"user-1");
        redeleted.DeletedById.Should().BeNull();
        redeleted.RestoredById.Should().BeNull();
    }

    [Fact]
    public async Task should_record_null_actor_when_navigation_base_restored_and_redeleted_anonymously()
    {
        // given
        await using var harness = await _CreateHarnessAsync<AuditedDbContext>();
        await using var db = harness.CreateContext();
        var userA = new TestAccount { Id = new("user-1") };
        db.Add(userA);
        var document = new AuditedDocument { Id = Guid.CreateVersion7(), Name = "doc" };
        db.Add(document);
        await db.SaveChangesAsync(AbortToken);
        document.Delete(_Start, userA.Id, userA);
        await db.SaveChangesAsync(AbortToken);
        _SignOut();

        // when
        document.Restore(_Start.AddMinutes(1));
        await db.SaveChangesAsync(AbortToken);
        document.Delete(_Start.AddMinutes(2));
        await db.SaveChangesAsync(AbortToken);

        // then
        document.DeletedBy.Should().BeNull();
        var saved = await harness.ReloadAsync(document);
        saved.DeletedAt.Should().Be(_Start.AddMinutes(2));
        saved.DeletedById.Should().BeNull();
        saved.RestoredAt.Should().Be(_Start.AddMinutes(1));
        saved.RestoredById.Should().BeNull();
    }

    [Fact]
    public async Task should_keep_transition_time_and_stamp_actor_when_navigation_base_deleted_without_actor()
    {
        // given
        await using var harness = await _CreateHarnessAsync<AuditedDbContext>();
        await using var db = harness.CreateContext();
        db.Add(new TestAccount { Id = new("user-1") });
        var document = new AuditedDocument { Id = Guid.CreateVersion7(), Name = "doc" };
        db.Add(document);
        await db.SaveChangesAsync(AbortToken);
        var deletedAt = _Start.AddDays(-1);
        _clock.Advance(TimeSpan.FromMinutes(5));

        // when
        document.Delete(deletedAt);
        await db.SaveChangesAsync(AbortToken);

        // then
        var saved = await harness.ReloadAsync(document);
        saved.CreatedById.Should().Be(_currentUser.UserId);
        saved.IsDeleted.Should().BeTrue();
        saved.DeletedAt.Should().Be(deletedAt);
        saved.DeletedById.Should().Be(_currentUser.UserId);
    }

    private void _SignOut()
    {
        _currentUser.UserId = null;
        _currentUser.IsAuthenticated = false;
    }

    private static IAuditedRow _Create(string kind)
    {
        return kind switch
        {
            nameof(AuditedNote) => new AuditedNote { Id = Guid.CreateVersion7(), Name = "note" },
            nameof(AuditedLedger) => new AuditedLedger { Id = Guid.CreateVersion7(), Name = "ledger" },
            nameof(DeletableNote) => new DeletableNote { Id = Guid.CreateVersion7(), Name = "note" },
            nameof(DeletableLedger) => new DeletableLedger { Id = Guid.CreateVersion7(), Name = "ledger" },
            _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, message: null),
        };
    }

    private async Task<Harness<TContext>> _CreateHarnessAsync<TContext>()
        where TContext : DbContext
    {
        var harness = new Harness<TContext>(_clock, _currentUser);

        try
        {
            await harness.InitializeAsync();

            return harness;
        }
        catch
        {
            await harness.DisposeAsync();

            throw;
        }
    }

    private sealed class Harness<TContext> : IAsyncDisposable
        where TContext : DbContext
    {
        private readonly SqliteConnection _connection = new("Data Source=:memory:");
        private readonly ServiceProvider _provider;
        private readonly List<AsyncServiceScope> _scopes = [];

        public Harness(TimeProvider clock, ICurrentUser currentUser)
        {
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddSingleton(clock);
            services.AddSingleton(currentUser);
            // The aggregate-root base raises lifecycle domain events on every save, which the pipeline refuses to drop.
            services.AddHeadlessDbContextServices().AddDomainEvents();
            services.AddDbContext<TContext>(options => options.UseSqlite(_connection));
            _provider = services.BuildServiceProvider();
        }

        public async Task InitializeAsync()
        {
            await _connection.OpenAsync(AbortToken);
            await using var db = CreateContext();
            await db.Database.EnsureCreatedAsync(AbortToken);
        }

        public ICurrentStampActor StampActor => _provider.GetRequiredService<ICurrentStampActor>();

        public TContext CreateContext()
        {
            var scope = _provider.CreateAsyncScope();
            _scopes.Add(scope);

            return scope.ServiceProvider.GetRequiredService<TContext>();
        }

        // A fresh context proves the stamped values reached the row, not just the tracked instance.
        public async Task<IAuditedRow> ReloadAsync(IAuditedRow entity)
        {
            return entity switch
            {
                AuditedNote note => await ReloadAsync(note),
                AuditedLedger ledger => await ReloadAsync(ledger),
                DeletableNote note => await ReloadAsync(note),
                DeletableLedger ledger => await ReloadAsync(ledger),
                _ => throw new ArgumentOutOfRangeException(nameof(entity)),
            };
        }

        public async Task<TEntity> ReloadAsync<TEntity>(TEntity entity)
            where TEntity : class, IEntity<Guid>
        {
            await using var db = CreateContext();

            return await db.Set<TEntity>().IgnoreNotDeletedFilter().SingleAsync(x => x.Id == entity.Id, AbortToken);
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

    private sealed class AuditedDbContext(DbContextOptions options) : HeadlessDbContext(options)
    {
        public DbSet<AuditedNote> AuditedNotes => Set<AuditedNote>();

        public DbSet<AuditedLedger> AuditedLedgers => Set<AuditedLedger>();

        public DbSet<DeletableNote> DeletableNotes => Set<DeletableNote>();

        public DbSet<DeletableLedger> DeletableLedgers => Set<DeletableLedger>();

        public DbSet<AuditedDocument> Documents => Set<AuditedDocument>();

        public DbSet<UpdateOnlyNote> UpdateOnlyNotes => Set<UpdateOnlyNote>();

        public DbSet<CreateOnlyNote> CreateOnlyNotes => Set<CreateOnlyNote>();

        public DbSet<TestAccount> Accounts => Set<TestAccount>();

        public override string DefaultSchema => "";
    }

    // Behavior the tests drive through each base's protected setters, as a consuming entity would.
    public interface IAuditedRow : IEntity<Guid>, ICreateAudit<UserId>, IUpdateAudit<UserId>
    {
        void Rename(string name);
    }

    public interface IDeletableRow : IAuditedRow, IDeleteAudit<UserId>
    {
        void SoftDelete();

        void Undelete();
    }

    public sealed class AuditedNote : AuditedEntity<Guid, UserId>, IAuditedRow
    {
        public required string Name { get; set; }

        public void Rename(string name) => Name = name;
    }

    public sealed class AuditedLedger : AuditedAggregateRoot<Guid, UserId>, IAuditedRow
    {
        public required string Name { get; set; }

        public void Rename(string name) => Name = name;
    }

    public sealed class DeletableNote : SoftDeletableEntity<Guid, UserId>, IDeletableRow
    {
        public required string Name { get; set; }

        public void Rename(string name) => Name = name;

        public void SoftDelete() => IsDeleted = true;

        public void Undelete() => IsDeleted = false;
    }

    public sealed class DeletableLedger : SoftDeletableAggregateRoot<Guid, UserId>, IDeletableRow
    {
        public required string Name { get; set; }

        public void Rename(string name) => Name = name;

        public void SoftDelete() => IsDeleted = true;

        public void Undelete() => IsDeleted = false;
    }

    public sealed class AuditedDocument : SoftDeletableAggregateRoot<Guid, UserId, TestAccount>
    {
        public required string Name { get; set; }
    }

    public sealed class UpdateOnlyNote : Entity<Guid>, IUpdateAudit<UserId>
    {
        public required string Name { get; set; }

        public DateTimeOffset? UpdatedAt { get; private set; }

        public UserId? UpdatedById { get; private set; }
    }

    public sealed class CreateOnlyNote : Entity<Guid>, ICreateAudit<UserId>
    {
        public required string Name { get; set; }

        public DateTimeOffset CreatedAt { get; private set; }

        public UserId? CreatedById { get; private set; }
    }

    public sealed class TestAccount
    {
        public required UserId Id { get; init; }
    }

    public sealed class UnauditedRow
    {
        public required Guid Id { get; init; }
    }

    private sealed class ModelOnlyDbContext(DbContextOptions options) : DbContext(options)
    {
        public DbSet<UnauditedRow> Rows => Set<UnauditedRow>();
    }
}
