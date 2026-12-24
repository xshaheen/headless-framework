// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;
using Headless;
using Headless.EntityFramework;
using Headless.Primitives;
using Headless.Testing.Tests;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Tests;

public sealed class SaveChangesOrConflictTests : TestBase
{
    [Fact]
    public async Task should_reject_null_arguments_for_dynamic_conflict_overload()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync(AbortToken);
        await using var db = new SimpleDbContext(
            new DbContextOptionsBuilder<SimpleDbContext>().UseSqlite(connection).Options
        );

        var nullContext = async () =>
            await HeadlessDbContextExtensions.SaveChangesOrConflictAsync(null!, static _ => null, AbortToken);
        var nullDescribe = async () =>
            await db.SaveChangesOrConflictAsync((Func<ConstraintViolation, ErrorDescriptor?>)null!, AbortToken);

        await nullContext.Should().ThrowAsync<ArgumentNullException>().WithParameterName("context");
        await nullDescribe.Should().ThrowAsync<ArgumentNullException>().WithParameterName("describe");
    }

    [Fact]
    public async Task should_save_and_return_written_count_when_no_constraint_is_violated()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync(AbortToken);
        await using var db = new SimpleDbContext(
            new DbContextOptionsBuilder<SimpleDbContext>().UseSqlite(connection).Options
        );
        await db.Database.EnsureCreatedAsync(AbortToken);

        db.Items.Add(new Item { Name = "ok" });

        var written = await db.SaveChangesOrConflictAsync(
            static _ => new ErrorDescriptor("items:conflict", "Conflict."),
            AbortToken
        );

        written.Should().Be(1);
    }

    [Fact]
    public async Task should_map_unnamed_unique_violation_dynamically_and_propagate_for_dictionary_overload()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync(AbortToken);
        await using var db = new SimpleDbContext(
            new DbContextOptionsBuilder<SimpleDbContext>().UseSqlite(connection).Options
        );
        await db.Database.EnsureCreatedAsync(AbortToken);

        db.Items.Add(new Item { Name = "dup" });
        await db.SaveChangesAsync(AbortToken);

        db.Items.Add(new Item { Name = "dup" });

        ConstraintViolation? captured = null;
        var act = async () =>
            await db.SaveChangesOrConflictAsync(
                violation =>
                {
                    captured = violation;
                    return new ErrorDescriptor(
                        "items:duplicate",
                        $"Duplicate '{((Item)violation.Entries[0].Entity).Name}'."
                    );
                },
                AbortToken
            );

        var ex = (await act.Should().ThrowAsync<ConflictException>()).Which;
        ex.Errors.Should().ContainSingle().Which.Code.Should().Be("items:duplicate");
        captured.Should().NotBeNull();
        captured!.Kind.Should().Be(ConstraintViolationKind.Unique);
        captured.ConstraintName.Should().BeNull();
        captured.Entries.Should().ContainSingle();

        // Dictionary overload safely skips unnamed violations and lets DbUpdateException propagate.
        var dictAct = async () =>
            await db.SaveChangesOrConflictAsync(
                new Dictionary<string, ErrorDescriptor>(StringComparer.Ordinal)
                {
                    ["IX_Items_Name"] = new("items:duplicate", "Duplicate."),
                },
                AbortToken
            );

        await dictAct.Should().ThrowAsync<DbUpdateException>();
    }

    [Fact]
    public async Task should_map_check_constraint_violation_dynamically()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync(AbortToken);
        await using var db = new SimpleDbContext(
            new DbContextOptionsBuilder<SimpleDbContext>().UseSqlite(connection).Options
        );
        await db.Database.EnsureCreatedAsync(AbortToken);

        db.Items.Add(new Item { Name = "bad", Quantity = -1 });

        ConstraintViolation? captured = null;
        var act = async () =>
            await db.SaveChangesOrConflictAsync(
                violation =>
                {
                    captured = violation;
                    return violation.Kind == ConstraintViolationKind.Check
                        ? new ErrorDescriptor("items:invalid_quantity", "Quantity must be non-negative.")
                        : null;
                },
                AbortToken
            );

        var ex = (await act.Should().ThrowAsync<ConflictException>()).Which;
        ex.Errors.Should().ContainSingle().Which.Code.Should().Be("items:invalid_quantity");
        captured.Should().NotBeNull();
        captured!.Kind.Should().Be(ConstraintViolationKind.Check);
        captured.Entries.Should().ContainSingle();
    }

    [Fact]
    public async Task should_map_a_postgresql_exclusion_violation_by_its_constraint_name_and_kind()
    {
        // SQLite has no EXCLUDE constraint, so the save fails the way Npgsql reports one: SQLSTATE 23P01 and the name.
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync(AbortToken);
        await using var db = new SimpleDbContext(
            new DbContextOptionsBuilder<SimpleDbContext>()
                .UseSqlite(connection)
                .AddInterceptors(new ExclusionFailureInterceptor("EX_Items_Window"))
                .Options
        );
        await db.Database.EnsureCreatedAsync(AbortToken);
        db.Items.Add(new Item { Name = "overlapping", Quantity = 1 });

        ConstraintViolation? captured = null;
        var named = async () =>
            await db.SaveChangesOrConflictAsync(
                "EX_Items_Window",
                new ErrorDescriptor("items:window_taken", "The window is taken."),
                AbortToken
            );
        var dynamic = async () =>
            await db.SaveChangesOrConflictAsync(
                violation =>
                {
                    captured = violation;
                    return null;
                },
                AbortToken
            );

        var conflict = (await named.Should().ThrowAsync<ConflictException>()).Which;
        conflict.Errors.Should().ContainSingle().Which.Code.Should().Be("items:window_taken");
        await dynamic.Should().ThrowAsync<DbUpdateException>();
        captured.Should().NotBeNull();
        captured!.Kind.Should().Be(ConstraintViolationKind.Exclusion);
        captured.ConstraintName.Should().Be("EX_Items_Window");
    }

    private sealed class ExclusionFailureInterceptor(string constraintName) : SaveChangesInterceptor
    {
        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default
        )
        {
            throw new DbUpdateException("save failed", new FakePostgresException("23P01", constraintName));
        }
    }

    private sealed class FakePostgresException(string sqlState, string constraintName)
        : DbException("fake PostgreSQL failure")
    {
        public override string SqlState { get; } = sqlState;

        public string ConstraintName { get; } = constraintName;
    }

    private sealed class Item
    {
        public int Id { get; set; }

        public required string Name { get; set; }

        public int Quantity { get; set; }
    }

    private sealed class SimpleDbContext(DbContextOptions<SimpleDbContext> options) : DbContext(options)
    {
        public DbSet<Item> Items => Set<Item>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Item>(entity =>
            {
                entity.HasIndex(static x => x.Name).IsUnique();
                entity.ToTable(t => t.HasCheckConstraint("CK_Items_Quantity_NonNegative", "Quantity >= 0"));
            });
        }
    }
}
