// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.EntityFramework;
using Headless.Primitives;
using Headless.Testing.Tests;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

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

    private sealed class Item
    {
        public int Id { get; set; }

        public required string Name { get; set; }
    }

    private sealed class SimpleDbContext(DbContextOptions<SimpleDbContext> options) : DbContext(options)
    {
        public DbSet<Item> Items => Set<Item>();
    }
}
