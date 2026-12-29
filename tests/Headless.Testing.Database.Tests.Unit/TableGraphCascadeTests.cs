// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Testing.Database;
using Headless.Testing.Database.Internal;
using Headless.Testing.Tests;

namespace Tests;

public sealed class TableGraphCascadeTests : TestBase
{
    [Fact]
    public void should_order_child_before_parent_across_single_and_multi_hop_cascading_preserved_tables()
    {
        var alphaParent = new DatabaseTable("app", "alpha_parent");
        var preserved1 = new DatabaseTable("app", "preserved_1");
        var preserved2 = new DatabaseTable("app", "preserved_2");
        var zebraChild = new DatabaseTable("app", "zebra_child");

        var graph = TableGraph.Build(
            [alphaParent, zebraChild],
            [
                new TableForeignKey(preserved1, alphaParent, IsCascadeDelete: true),
                new TableForeignKey(preserved2, preserved1, IsCascadeDelete: true),
                new TableForeignKey(zebraChild, preserved2, IsCascadeDelete: false),
            ],
            StringComparer.Ordinal
        );

        graph.CyclicalTables.Should().BeEmpty();
        graph.OrderedTables.Should().Equal([zebraChild, alphaParent]);
    }

    [Fact]
    public void should_detect_cycle_crossing_a_cascading_preserved_table()
    {
        var alphaParent = new DatabaseTable("app", "alpha_parent");
        var preserved = new DatabaseTable("app", "preserved");
        var zebraChild = new DatabaseTable("app", "zebra_child");

        var graph = TableGraph.Build(
            [alphaParent, zebraChild],
            [
                new TableForeignKey(preserved, alphaParent, IsCascadeDelete: true),
                new TableForeignKey(zebraChild, preserved, IsCascadeDelete: false),
                new TableForeignKey(alphaParent, zebraChild, IsCascadeDelete: false),
            ],
            StringComparer.Ordinal
        );

        graph.CyclicalTables.Should().BeEquivalentTo([alphaParent, zebraChild]);
        graph.OrderedGroups.Should().ContainSingle().Which.IsCycle.Should().BeTrue();
    }

    [Fact]
    public void should_not_add_transitive_edge_when_preserved_table_does_not_cascade_delete()
    {
        var alphaParent = new DatabaseTable("app", "alpha_parent");
        var preserved = new DatabaseTable("app", "preserved");
        var zebraChild = new DatabaseTable("app", "zebra_child");

        var graph = TableGraph.Build(
            [alphaParent, zebraChild],
            [
                new TableForeignKey(preserved, alphaParent, IsCascadeDelete: false),
                new TableForeignKey(zebraChild, preserved, IsCascadeDelete: false),
                new TableForeignKey(alphaParent, zebraChild, IsCascadeDelete: false),
            ],
            StringComparer.Ordinal
        );

        graph.CyclicalTables.Should().BeEmpty();
        graph.OrderedTables.Should().Equal([alphaParent, zebraChild]);
    }
}
