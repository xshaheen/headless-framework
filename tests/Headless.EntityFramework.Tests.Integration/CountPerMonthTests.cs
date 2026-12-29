// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Testing.Testcontainers;
using Headless.Testing.Tests;
using Microsoft.EntityFrameworkCore;

namespace Tests;

/// <summary>
/// Proves on each engine that a month count puts every row into the month it has at the offset of the range, whatever
/// offset the row was stored with.
/// </summary>
public abstract class CountPerMonthTests(IMonthCountFixture fixture) : TestBase
{
    [Theory]
    [InlineData(2, 1, 2)]
    [InlineData(0, 1, 1)]
    [InlineData(-5, 2, 1)]
    public async Task should_count_each_row_in_its_month_at_the_offset_of_the_range(
        int offsetHours,
        int expectedInFebruary,
        int expectedInMarch
    )
    {
        // given
        var offset = TimeSpan.FromHours(offsetHours);
        await using var db = fixture.CreateContext();

        // when: the month of the start itself is not part of the result
        var counts = await db.Events.CountPerMonthAsync(
            static row => row.At,
            new DateTimeOffset(2026, 1, 15, 0, 0, 0, offset),
            new DateTimeOffset(2026, 3, 15, 0, 0, 0, offset),
            AbortToken
        );

        // then
        counts
            .Select(static month => (month.Date, month.Count))
            .Should()
            .Equal(
                (new DateTimeOffset(2026, 2, 1, 0, 0, 0, offset), expectedInFebruary),
                (new DateTimeOffset(2026, 3, 1, 0, 0, 0, offset), expectedInMarch)
            );
    }

    [Fact]
    public async Task should_count_rows_near_max_value_with_positive_offset_without_overflow()
    {
        var offset = TimeSpan.FromHours(2);
        await using var db = fixture.CreateContext();

        var counts = await db.Events.CountPerMonthAsync(
            static row => row.At,
            new DateTimeOffset(9999, 10, 15, 0, 0, 0, offset),
            DateTimeOffset.MaxValue,
            AbortToken
        );

        counts
            .Select(static month => (month.Date, month.Count))
            .Should()
            .Equal(
                (new DateTimeOffset(9999, 11, 1, 0, 0, 0, offset), 1),
                (new DateTimeOffset(9999, 12, 1, 0, 0, 0, offset), 2)
            );
    }
}

public interface IMonthCountFixture
{
    MonthCountDbContext CreateContext();
}

public sealed class MonthCountEvent
{
    public Guid Id { get; set; }

    public DateTimeOffset At { get; set; }
}

public sealed class MonthCountDbContext(DbContextOptions<MonthCountDbContext> options) : DbContext(options)
{
    public DbSet<MonthCountEvent> Events => Set<MonthCountEvent>();

    /// <summary>Stores one event on each side of the month edges of the tested offsets.</summary>
    public async Task SeedAsync(TimeSpan storedOffset, CancellationToken cancellationToken)
    {
        await Database.EnsureCreatedAsync(cancellationToken);

        DateTimeOffset[] instants =
        [
            new(2026, 1, 31, 21, 0, 0, TimeSpan.Zero),
            new(2026, 1, 31, 23, 0, 0, TimeSpan.Zero),
            new(2026, 2, 28, 23, 0, 0, TimeSpan.Zero),
            new(2026, 3, 1, 3, 0, 0, TimeSpan.Zero),
            new(2026, 4, 1, 2, 0, 0, TimeSpan.Zero),
            new(9999, 11, 30, 21, 0, 0, TimeSpan.Zero),
            new(9999, 11, 30, 23, 0, 0, TimeSpan.Zero),
            new(9999, 12, 31, 23, 30, 0, TimeSpan.Zero),
        ];

        Events.AddRange(
            instants.Select(instant => new MonthCountEvent
            {
                Id = Guid.CreateVersion7(),
                At =
                    storedOffset > TimeSpan.Zero && instant.UtcTicks > DateTime.MaxValue.Ticks - storedOffset.Ticks
                        ? instant
                        : instant.ToOffset(storedOffset),
            })
        );

        await SaveChangesAsync(cancellationToken);
    }
}

public sealed class PostgreSqlMonthCountFixture : HeadlessPostgreSqlFixture, IMonthCountFixture
{
    public MonthCountDbContext CreateContext()
    {
        return new(new DbContextOptionsBuilder<MonthCountDbContext>().UseNpgsql(ConnectionString).Options);
    }

    protected override async ValueTask InitializeAsync()
    {
        await base.InitializeAsync();
        await using var db = CreateContext();
        await db.SeedAsync(TimeSpan.Zero, TestContext.Current.CancellationToken);
    }
}

/// <summary>SQL Server itself, because Azure SQL Edge does not know <c>AT TIME ZONE</c>.</summary>
public sealed class SqlServerMonthCountFixture : HeadlessSqlServerFixture, IMonthCountFixture
{
    protected override string Image => TestImages.MsSqlServer;

    public MonthCountDbContext CreateContext()
    {
        return new(new DbContextOptionsBuilder<MonthCountDbContext>().UseSqlServer(ConnectionString).Options);
    }

    protected override async ValueTask InitializeAsync()
    {
        await base.InitializeAsync();
        await using var db = CreateContext();

        // SQL Server keeps the offset of each value, and its date parts read the month at that offset.
        await db.SeedAsync(TimeSpan.FromHours(9), TestContext.Current.CancellationToken);
    }
}

public sealed class PostgreSqlCountPerMonthTests(PostgreSqlMonthCountFixture fixture)
    : CountPerMonthTests(fixture),
        IClassFixture<PostgreSqlMonthCountFixture>;

public sealed class SqlServerCountPerMonthTests(SqlServerMonthCountFixture fixture)
    : CountPerMonthTests(fixture),
        IClassFixture<SqlServerMonthCountFixture>;
