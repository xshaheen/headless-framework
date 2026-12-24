// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.EntityFramework;
using Headless.Primitives;
using Headless.Testing.Tests;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace Tests;

public sealed class OptionalComplexValueTests : TestBase
{
    [Fact]
    public async Task should_store_a_missing_and_a_present_money_and_phone_when_the_property_is_nullable()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync(AbortToken);
        var options = new DbContextOptionsBuilder<OptionalDbContext>().UseSqlite(connection).Options;

        await using (var context = new OptionalDbContext(options))
        {
            await context.Database.EnsureCreatedAsync(AbortToken);
            context.AddRange(
                new OptionalRow { Id = 1 },
                new OptionalRow
                {
                    Id = 2,
                    Discount = new Money(12.5m, "EGP"),
                    Phone = new PhoneNumber(20, "1000000000"),
                }
            );
            await context.SaveChangesAsync(AbortToken);
        }

        await using var reader = new OptionalDbContext(options);
        var rows = await reader.Rows.OrderBy(static row => row.Id).ToListAsync(AbortToken);

        rows[0].Discount.Should().BeNull();
        rows[0].Phone.Should().BeNull();
        rows[1].Discount.Should().Be(new Money(12.5m, "EGP"));
        rows[1].Phone.Should().Be(new PhoneNumber(20, "1000000000"));
    }

    private sealed class OptionalDbContext(DbContextOptions<OptionalDbContext> options) : DbContext(options)
    {
        public DbSet<OptionalRow> Rows => Set<OptionalRow>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            var entity = modelBuilder.Entity<OptionalRow>();
            entity.HasKey(static row => row.Id);
            entity.Property(static row => row.Id).ValueGeneratedNever();
            entity.HasComplexMoney(static row => row.Discount);
            entity.HasComplexPhoneNumber(static row => row.Phone);
        }
    }

    private sealed class OptionalRow
    {
        public int Id { get; init; }

        public Money? Discount { get; init; }

        public PhoneNumber? Phone { get; init; }
    }
}
