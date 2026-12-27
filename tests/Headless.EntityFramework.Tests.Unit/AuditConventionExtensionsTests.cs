// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Domain;
using Headless.Testing.Tests;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;

namespace Tests;

/// <summary>
/// The typed update and delete audit extensions map every actor as optional, because a row has no updater or deleter
/// until its first update or soft delete.
/// </summary>
public sealed class AuditConventionExtensionsTests : TestBase
{
    private static readonly DateTimeOffset _Now = new(2026, 1, 2, 3, 4, 5, TimeSpan.Zero);

    [Fact]
    public async Task should_map_optional_actors_when_actor_id_is_nullable_value_type()
    {
        await using var connection = await _OpenConnectionAsync();
        await using var db = new NullableIdDbContext(_Options<NullableIdDbContext>(connection));

        _AssertOptionalActors(db.Model.FindEntityType(typeof(NullableIdDocument))!);
    }

    [Fact]
    public async Task should_map_optional_actors_when_actor_id_is_reference_type()
    {
        await using var connection = await _OpenConnectionAsync();
        await using var db = new ReferenceIdDbContext(_Options<ReferenceIdDbContext>(connection));

        _AssertOptionalActors(db.Model.FindEntityType(typeof(ReferenceIdDocument))!);
    }

    [Fact]
    public async Task should_save_row_without_actors_and_then_record_each_transition()
    {
        // given
        await using var connection = await _OpenConnectionAsync();
        var actor = new Account { Id = Guid.NewGuid() };
        var document = new NullableIdDocument { Id = Guid.NewGuid() };

        await using (var db = new NullableIdDbContext(_Options<NullableIdDbContext>(connection)))
        {
            await db.Database.EnsureCreatedAsync(AbortToken);
            db.AddRange(actor, document);

            // when: nobody updated, deleted, or restored the row yet
            await db.SaveChangesAsync(AbortToken);
        }

        // then
        var created = await _ReadAsync(connection, document.Id);
        created.IsDeleted.Should().BeFalse();
        created.UpdatedById.Should().BeNull();
        created.DeletedById.Should().BeNull();
        created.RestoredById.Should().BeNull();

        // when
        await using (var db = new NullableIdDbContext(_Options<NullableIdDbContext>(connection)))
        {
            var tracked = await db.Set<NullableIdDocument>().SingleAsync(x => x.Id == document.Id, AbortToken);
            tracked.Update(_Now, actor.Id);
            tracked.Delete(_Now.AddMinutes(1), actor.Id);
            await db.SaveChangesAsync(AbortToken);
        }

        // then
        var deleted = await _ReadAsync(connection, document.Id);
        deleted.UpdatedAt.Should().Be(_Now);
        deleted.UpdatedById.Should().Be(actor.Id);
        deleted.IsDeleted.Should().BeTrue();
        deleted.DeletedAt.Should().Be(_Now.AddMinutes(1));
        deleted.DeletedById.Should().Be(actor.Id);

        // when
        await using (var db = new NullableIdDbContext(_Options<NullableIdDbContext>(connection)))
        {
            var tracked = await db.Set<NullableIdDocument>().SingleAsync(x => x.Id == document.Id, AbortToken);
            tracked.Restore(_Now.AddMinutes(2), actor.Id);
            await db.SaveChangesAsync(AbortToken);
        }

        // then
        var restored = await _ReadAsync(connection, document.Id);
        restored.IsDeleted.Should().BeFalse();
        restored.RestoredAt.Should().Be(_Now.AddMinutes(2));
        restored.RestoredById.Should().Be(actor.Id);
    }

    [Theory]
    [InlineData(true, nameof(IUpdateAudit<>.UpdatedById))]
    [InlineData(false, nameof(IDeleteAudit<>.DeletedById))]
    public async Task should_refuse_model_when_actor_id_cannot_hold_null(bool configureUpdate, string property)
    {
        await using var connection = await _OpenConnectionAsync();
        await using var db = new RequiredIdDbContext(_Options<RequiredIdDbContext>(connection), configureUpdate);

        var buildModel = () => db.Model;

        buildModel.Should().Throw<InvalidOperationException>().WithMessage($"*{property}*");
    }

    private static void _AssertOptionalActors(IEntityType entity)
    {
        var isDeleted = entity.FindProperty(nameof(IDeleteAudit.IsDeleted))!;
        isDeleted.IsNullable.Should().BeFalse();
        isDeleted.GetDefaultValue().Should().Be(false);

        string[] timestamps =
        [
            nameof(IUpdateAudit.UpdatedAt),
            nameof(IDeleteAudit.DeletedAt),
            nameof(IDeleteAudit.RestoredAt),
        ];
        timestamps.Should().OnlyContain(name => entity.FindProperty(name)!.IsNullable);

        (string Navigation, string ForeignKey)[] actors =
        [
            (nameof(IUpdateAudit<,>.UpdatedBy), nameof(IUpdateAudit<>.UpdatedById)),
            (nameof(IDeleteAudit<,>.DeletedBy), nameof(IDeleteAudit<>.DeletedById)),
            (nameof(IDeleteAudit<,>.RestoredBy), nameof(IDeleteAudit<>.RestoredById)),
        ];

        foreach (var (navigation, foreignKeyName) in actors)
        {
            var foreignKey = entity.FindNavigation(navigation)!.ForeignKey;
            foreignKey.Properties.Should().ContainSingle().Which.Name.Should().Be(foreignKeyName);
            foreignKey.Properties[0].IsNullable.Should().BeTrue();
            foreignKey.IsRequired.Should().BeFalse();
            foreignKey.DeleteBehavior.Should().Be(DeleteBehavior.Restrict);
        }
    }

    private static async Task<SqliteConnection> _OpenConnectionAsync()
    {
        var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync(AbortToken);

        return connection;
    }

    private static DbContextOptions<TContext> _Options<TContext>(SqliteConnection connection)
        where TContext : DbContext
    {
        return new DbContextOptionsBuilder<TContext>().UseSqlite(connection).Options;
    }

    private static async Task<NullableIdDocument> _ReadAsync(SqliteConnection connection, Guid id)
    {
        await using var db = new NullableIdDbContext(_Options<NullableIdDbContext>(connection));

        return await db.Set<NullableIdDocument>().AsNoTracking().SingleAsync(x => x.Id == id, AbortToken);
    }

    public sealed class Account : Entity<Guid>;

    public sealed class NamedAccount : Entity<string>;

    public sealed class NullableIdDocument : SoftDeletableEntity<Guid, Guid?, Account>;

    public sealed class ReferenceIdDocument : SoftDeletableEntity<Guid, string, NamedAccount>;

    public sealed class RequiredIdDocument : SoftDeletableEntity<Guid, Guid, Account>;

    private sealed class NullableIdDbContext(DbContextOptions<NullableIdDbContext> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<NullableIdDocument>(entity =>
            {
                entity.ConfigureUpdateAudit<Guid?, NullableIdDocument, Account>();
                entity.ConfigureDeleteAudit<Guid?, NullableIdDocument, Account>();
            });
        }
    }

    private sealed class ReferenceIdDbContext(DbContextOptions<ReferenceIdDbContext> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<ReferenceIdDocument>(entity =>
            {
                entity.ConfigureUpdateAudit<string, ReferenceIdDocument, NamedAccount>();
                entity.ConfigureDeleteAudit<string, ReferenceIdDocument, NamedAccount>();
            });
        }
    }

    private sealed class RequiredIdDbContext(DbContextOptions<RequiredIdDbContext> options, bool configureUpdate)
        : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<RequiredIdDocument>(entity =>
            {
                if (configureUpdate)
                {
                    entity.ConfigureUpdateAudit<Guid, RequiredIdDocument, Account>();
                }
                else
                {
                    entity.ConfigureDeleteAudit<Guid, RequiredIdDocument, Account>();
                }
            });
        }
    }
}
