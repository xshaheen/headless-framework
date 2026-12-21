// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Testing.Database;
using Headless.Testing.Database.Internal;
using Headless.Testing.Tests;

namespace Tests;

public sealed class TableGraphTests : TestBase
{
    [Fact]
    public void should_order_children_before_parents_across_chains_and_diamonds()
    {
        var grandparent = new DatabaseTable("app", "customers");
        var parentA = new DatabaseTable("app", "orders");
        var parentB = new DatabaseTable("app", "invoices");
        var child = new DatabaseTable("app", "payments");
        var standalone = new DatabaseTable("app", "logs");

        var graph = TableGraph.Build(
            [grandparent, parentA, parentB, child, standalone],
            [(parentA, grandparent), (parentB, grandparent), (child, parentA), (child, parentB)],
            StringComparer.Ordinal
        );

        graph.CyclicalTables.Should().BeEmpty();
        graph.OrderedTables.Should().HaveCount(5);

        var pos = graph.OrderedTables.Select((t, i) => (t, i)).ToDictionary(x => x.t, x => x.i);
        pos[child].Should().BeLessThan(pos[parentA]);
        pos[child].Should().BeLessThan(pos[parentB]);
        pos[parentA].Should().BeLessThan(pos[grandparent]);
        pos[parentB].Should().BeLessThan(pos[grandparent]);
    }

    [Fact]
    public void should_not_treat_self_referencing_table_as_a_cycle()
    {
        var categories = new DatabaseTable("app", "categories");

        var graph = TableGraph.Build([categories], [(categories, categories)], StringComparer.Ordinal);

        graph.CyclicalTables.Should().BeEmpty();
        graph.OrderedGroups.Should().ContainSingle().Which.IsCycle.Should().BeFalse();
    }

    [Fact]
    public void should_group_multi_table_cycles_and_position_them_between_their_children_and_parents()
    {
        // child -> cycleA <-> cycleB -> cycleC -> cycleA, and cycleB -> parent
        var child = new DatabaseTable("app", "cycle_child");
        var cycleA = new DatabaseTable("app", "cycle_a");
        var cycleB = new DatabaseTable("app", "cycle_b");
        var cycleC = new DatabaseTable("app", "cycle_c");
        var parent = new DatabaseTable("app", "cycle_parent");

        var graph = TableGraph.Build(
            [parent, cycleA, cycleB, cycleC, child],
            [(child, cycleA), (cycleA, cycleB), (cycleB, cycleC), (cycleC, cycleA), (cycleB, parent)],
            StringComparer.Ordinal
        );

        graph.CyclicalTables.Should().BeEquivalentTo([cycleA, cycleB, cycleC]);
        graph.OrderedGroups.Should().HaveCount(3);
        graph.OrderedGroups[0].Should().BeEquivalentTo(new TableDeleteGroup([child], IsCycle: false));
        graph.OrderedGroups[1].IsCycle.Should().BeTrue();
        graph.OrderedGroups[1].Tables.Should().BeEquivalentTo([cycleA, cycleB, cycleC]);
        graph.OrderedGroups[2].Should().BeEquivalentTo(new TableDeleteGroup([parent], IsCycle: false));
    }

    [Fact]
    public void should_ignore_edges_whose_endpoints_are_not_in_the_resettable_table_set()
    {
        var orders = new DatabaseTable("app", "orders");
        var preservedCountries = new DatabaseTable("app", "countries");

        var graph = TableGraph.Build(
            [orders],
            [(orders, preservedCountries), (preservedCountries, orders)],
            StringComparer.Ordinal
        );

        graph.CyclicalTables.Should().BeEmpty();
        graph.OrderedTables.Should().Equal([orders]);
    }
}
