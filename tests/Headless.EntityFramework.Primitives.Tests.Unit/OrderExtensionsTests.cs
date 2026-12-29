// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.EntityFramework;
using Headless.Primitives;
using Headless.Testing.Tests;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace Tests;

public sealed class OrderExtensionsTests : TestBase
{
    private sealed record Item(string Name, int Priority, int Month);

    private sealed class NonComparableItem(string name, int priority)
    {
        public string Name { get; } = name;

        public int Priority { get; } = priority;
    }

    private sealed class OrderTestRow
    {
        public int Id { get; set; }

        public string Name { get; set; } = "";

        public int Priority { get; set; }
    }

    private sealed class OrderTestDbContext(DbContextOptions<OrderTestDbContext> options) : DbContext(options)
    {
        public DbSet<OrderTestRow> Rows => Set<OrderTestRow>();
    }

    private readonly List<Item> _items =
    [
        new("alpha", 2, 01),
        new("beta", 1, 03),
        new("beta", 2, 02),
        new("alpha", 1, 04),
    ];

    [Fact]
    public void should_order_by_single_property_when_one_order_supplied()
    {
        // given
        var orders = new[] { new OrderBy("Name", Ascending: true) };

        // when
        var result = _items.AsQueryable().OrderBy(orders).Select(x => x.Name).ToList();

        // then
        result.Should().Equal("alpha", "alpha", "beta", "beta");
    }

    [Fact]
    public void should_apply_all_orders_in_sequence_when_two_orders_supplied()
    {
        // given — primary Name asc, secondary Priority asc
        var orders = new[] { new OrderBy("Name", Ascending: true), new OrderBy("Priority", Ascending: true) };

        // when
        var result = _items.AsQueryable().OrderBy(orders).Select(x => $"{x.Name}/{x.Priority}").ToList();

        // then — without the secondary, alpha/1 and alpha/2 could appear in any order
        result.Should().Equal("alpha/1", "alpha/2", "beta/1", "beta/2");
    }

    [Fact]
    public void should_apply_three_level_ordering_when_three_orders_supplied()
    {
        // given — Name asc, Priority desc, Month asc
        var orders = new[]
        {
            new OrderBy("Name", Ascending: true),
            new OrderBy("Priority", Ascending: false),
            new OrderBy("Month", Ascending: true),
        };

        // when
        var result = _items.AsQueryable().OrderBy(orders).Select(x => $"{x.Name}/{x.Priority}/{x.Month}").ToList();

        // then — alpha grouped first (asc), inside Priority desc, no ties on Month so the third key
        // does not change order but its presence must not throw or discard the prior two
        result.Should().Equal("alpha/2/1", "alpha/1/4", "beta/2/2", "beta/1/3");
    }

    [Fact]
    public void should_apply_custom_comparer_when_ordering_by_value_type_property()
    {
        var reverseIntComparer = Comparer<object>.Create(
            (left, right) => Comparer<int>.Default.Compare((int)right, (int)left)
        );

        var ordered = _items
            .AsQueryable()
            .OrderBy("Priority", reverseIntComparer)
            .ThenBy("Month", reverseIntComparer)
            .Select(x => $"{x.Priority}/{x.Month}")
            .ToList();

        ordered.Should().Equal("2/2", "2/1", "1/4", "1/3");

        var orderedDesc = _items
            .AsQueryable()
            .OrderByDescending("Priority", reverseIntComparer)
            .ThenByDescending("Month", reverseIntComparer)
            .Select(x => $"{x.Priority}/{x.Month}")
            .ToList();

        orderedDesc.Should().Equal("1/3", "1/4", "2/1", "2/2");
    }

    [Fact]
    public void should_preserve_existing_order_and_allow_then_by_for_non_comparable_items_when_orders_empty()
    {
        // given
        var items = new[]
        {
            new NonComparableItem("beta", 2),
            new NonComparableItem("alpha", 1),
            new NonComparableItem("gamma", 3),
        };

        // when
        var emptySpanResult = items.AsQueryable().OrderBy([]).Select(x => x.Name).ToList();
        var emptyListResult = items.AsQueryable().OrderBy(new List<OrderBy>()).Select(x => x.Name).ToList();
        var chainedResult = items.AsQueryable().OrderBy([]).ThenBy(x => x.Priority).Select(x => x.Name).ToList();

        // then
        emptySpanResult.Should().Equal("beta", "alpha", "gamma");
        emptyListResult.Should().Equal("beta", "alpha", "gamma");
        chainedResult.Should().Equal("alpha", "beta", "gamma");
    }

    [Fact]
    public void should_throw_argument_null_exception_when_orders_list_is_null()
    {
        List<OrderBy> nullOrders = null!;

        var act = () => _items.AsQueryable().OrderBy(nullOrders);

        act.Should().Throw<ArgumentNullException>().WithParameterName("orders");
    }

    [Fact]
    public async Task should_translate_empty_orders_alone_and_with_then_by_on_ef_core_sqlite()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync(AbortToken);

        var options = new DbContextOptionsBuilder<OrderTestDbContext>().UseSqlite(connection).Options;
        await using var context = new OrderTestDbContext(options);
        await context.Database.EnsureCreatedAsync(AbortToken);

        context.Rows.AddRange(
            new OrderTestRow
            {
                Id = 1,
                Name = "charlie",
                Priority = 2,
            },
            new OrderTestRow
            {
                Id = 2,
                Name = "alpha",
                Priority = 1,
            },
            new OrderTestRow
            {
                Id = 3,
                Name = "bravo",
                Priority = 3,
            }
        );
        await context.SaveChangesAsync(AbortToken);

        // Empty list alone translates and returns all rows
        var alone = await context.Rows.AsNoTracking().OrderBy(new List<OrderBy>()).ToListAsync(AbortToken);
        alone.Select(x => x.Id).Should().BeEquivalentTo([1, 2, 3]);

        // Empty list followed by ThenBy translates and sorts by the ThenBy key
        var withThenBy = await context
            .Rows.AsNoTracking()
            .OrderBy(new List<OrderBy>())
            .ThenBy(x => x.Priority)
            .Select(x => x.Name)
            .ToListAsync(AbortToken);
        withThenBy.Should().Equal("alpha", "charlie", "bravo");

        // Empty list after an order keeps that order
        var alreadyOrdered = await context
            .Rows.OrderBy(x => x.Name)
            .OrderBy(new List<OrderBy>())
            .Select(x => x.Name)
            .ToListAsync(AbortToken);
        alreadyOrdered.Should().Equal("alpha", "bravo", "charlie");
    }

    [Fact]
    public void should_keep_the_order_and_let_then_by_refine_it_when_orders_are_empty()
    {
        var ordered = _items.AsQueryable().OrderBy(x => x.Name).OrderBy([]);

        ordered.Select(x => x.Month).Should().Equal(01, 04, 03, 02);
        ordered.ThenBy(x => x.Priority).Select(x => x.Month).Should().Equal(04, 01, 03, 02);
    }

    [Fact]
    public void should_throw_invalid_order_property_exception_when_the_property_does_not_exist()
    {
        var act = () => _items.AsQueryable().OrderBy("MissingProperty");
        act.Should().Throw<InvalidOrderPropertyException>();
    }
}
