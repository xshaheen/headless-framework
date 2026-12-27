// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.NetTopologySuite;
using NetTopologySuite.Algorithm;
using NetTopologySuite.Geometries;

namespace Tests.GeoExtensions;

public sealed class SimplifyTests
{
    private static GeometryFactory Factory => GeoServices.GeometryFactory;

    [Fact]
    public void should_reduce_vertex_count_when_simplify_geometry()
    {
        // given - polygon with many vertices (scaled to geographic coordinates)
        var complex = _CreateComplexPolygon();
        var originalCount = complex.Coordinates.Length;

        // when - simplify with larger tolerance to ensure reduction
        var simplified = ((Geometry)complex).Simplify(0.1);

        // then - should have fewer vertices
        simplified.Coordinates.Length.Should().BeLessThan(originalCount);
    }

    [Fact]
    public void should_preserve_topology_when_simplify_geometry()
    {
        // given
        var complex = _CreateComplexPolygon();

        // when
        var simplified = ((Geometry)complex).Simplify();

        // then - result should be valid geometry
        simplified.IsValid.Should().BeTrue();
    }

    [Fact]
    public void should_fix_invalid_result_when_simplify_geometry()
    {
        // given - create a polygon that when simplified might become invalid
        // Use larger tolerance to force aggressive simplification
        var complex = _CreateComplexPolygon();

        // when - simplify with larger tolerance
        var simplified = ((Geometry)complex).Simplify(GeoConstants.Around111MDegrees);

        // then - result should still be valid (auto-fixed if needed)
        simplified.IsValid.Should().BeTrue();
    }

    [Fact]
    public void should_return_empty_unchanged_when_simplify_polygon()
    {
        // given
        var empty = Factory.CreatePolygon();

        // when
        var result = empty.Simplify();

        // then
        result.Should().BeSameAs(empty);
    }

    [Fact]
    public void should_maintain_ccw_orientation_when_simplify_polygon()
    {
        // given - polygon with many vertices
        var complex = _CreateComplexPolygon();

        // when
        var simplified = complex.Simplify();

        // then - should maintain CCW orientation for shell
        if (!simplified.IsEmpty)
        {
            Orientation.IsCCW(simplified.Shell.CoordinateSequence).Should().BeTrue();
        }
    }

    [Fact]
    public void should_use_default_tolerance_when_simplify_polygon()
    {
        // given - polygon with many vertices
        var complex = _CreateComplexPolygon();

        // when - simplify without specifying tolerance (uses Around1MDegrees)
        var simplified1 = complex.Simplify();
        var simplified2 = complex.Simplify(GeoConstants.Around1MDegrees);

        // then - both should produce equivalent results
        simplified1.EqualsExact(simplified2).Should().BeTrue();
    }

    [Fact]
    public void should_simplify_all_polygons_when_simplify_multipolygon()
    {
        // given - multipolygon with two complex polygons
        var poly1 = _CreateComplexPolygon();
        var poly2 = _CreateOffsetComplexPolygon(5);
        var multi = Factory.CreateMultiPolygon([poly1, poly2]);
        var originalCounts = multi.Geometries.ConvertAll(g => g.Coordinates.Length);

        // when - use larger tolerance to ensure simplification
        var simplified = multi.Simplify(0.1);

        // then - each polygon should be simplified
        simplified.NumGeometries.Should().Be(2);
        for (var i = 0; i < simplified.NumGeometries; i++)
        {
            simplified.GetGeometryN(i).Coordinates.Length.Should().BeLessThan(originalCounts[i]);
        }
    }

    [Fact]
    public void should_orient_repaired_geometry_ccw_when_simplify_geometry()
    {
        // given - self-intersecting bowtie and a collection containing a CW polygon with CCW hole
        Geometry bowtie = Factory.CreatePolygon([
            new Coordinate(0, 0),
            new Coordinate(1, 1),
            new Coordinate(1, 0),
            new Coordinate(0, 1),
            new Coordinate(0, 0),
        ]);
        Geometry collection = Factory.CreateGeometryCollection([
            _CreateCwPolygonWithCcwHole(),
            Factory.CreatePoint(new Coordinate(5, 5)),
        ]);

        // when
        var simplifiedBowtie = bowtie.Simplify();
        var simplifiedCollection = collection.Simplify();

        // then
        simplifiedBowtie.IsValid.Should().BeTrue();
        var bowtiePolygons = simplifiedBowtie.GetPolygonsOrEmpty().Cast<Polygon>().ToArray();
        bowtiePolygons.Should().NotBeEmpty();
        foreach (var polygon in bowtiePolygons)
        {
            Orientation.IsCCW(polygon.Shell.CoordinateSequence).Should().BeTrue();
        }

        simplifiedCollection.IsValid.Should().BeTrue();
        var collectionPolygon = simplifiedCollection
            .GetPolygonsOrEmpty()
            .Cast<Polygon>()
            .Should()
            .ContainSingle()
            .Which;
        Orientation.IsCCW(collectionPolygon.Shell.CoordinateSequence).Should().BeTrue();
        collectionPolygon.Holes.Should().ContainSingle();
        Orientation.IsCCW(collectionPolygon.Holes[0].CoordinateSequence).Should().BeFalse();
    }

    [Fact]
    public void should_throw_argument_exception_when_simplify_geometry_collapses_to_empty()
    {
        // given - degenerate collinear polygon that collapses to empty on repair
        Geometry collinear = Factory.CreatePolygon([
            new Coordinate(0, 0),
            new Coordinate(1, 0),
            new Coordinate(2, 0),
            new Coordinate(1, 0),
            new Coordinate(0, 0),
        ]);

        // when
        var act = () => collinear.Simplify();

        // then
        act.Should().ThrowExactly<ArgumentException>();
    }

    [Fact]
    public void should_throw_argument_exception_when_simplify_polygon_collapses_to_empty()
    {
        // given - degenerate collinear polygon that collapses to empty on repair
        var collinear = Factory.CreatePolygon([
            new Coordinate(0, 0),
            new Coordinate(1, 0),
            new Coordinate(2, 0),
            new Coordinate(1, 0),
            new Coordinate(0, 0),
        ]);

        // when
        var act = () => collinear.Simplify();

        // then - the same type as for a variable typed as Geometry
        act.Should().ThrowExactly<ArgumentException>();
    }

    [Fact]
    public void should_throw_argument_exception_when_simplify_multipolygon_member_collapses_to_empty()
    {
        // given - a sound member beside a degenerate collinear one that collapses to empty on repair
        var collinear = Factory.CreatePolygon([
            new Coordinate(20, 0),
            new Coordinate(21, 0),
            new Coordinate(22, 0),
            new Coordinate(21, 0),
            new Coordinate(20, 0),
        ]);
        var multiPolygon = Factory.CreateMultiPolygon([_CreateCwPolygonWithCcwHole(), collinear]);

        // when
        var act = () => multiPolygon.Simplify();

        // then
        act.Should().ThrowExactly<ArgumentException>();
    }

    [Fact]
    public void should_throw_invalid_operation_when_simplify_polygon_turns_into_multipolygon()
    {
        // given - two squares joined by a corridor without width, which the repair splits apart
        var polygon = Factory.CreatePolygon([
            new Coordinate(0, 0),
            new Coordinate(2, 0),
            new Coordinate(2, 1),
            new Coordinate(4, 1),
            new Coordinate(4, 0),
            new Coordinate(6, 0),
            new Coordinate(6, 2),
            new Coordinate(4, 2),
            new Coordinate(4, 1),
            new Coordinate(2, 1),
            new Coordinate(2, 2),
            new Coordinate(0, 2),
            new Coordinate(0, 0),
        ]);

        // when
        var simplifiedGeometry = ((Geometry)polygon).Simplify();
        var act = () => polygon.Simplify();

        // then - only the overload that returns a Polygon has no way to hand both squares back
        simplifiedGeometry.Should().BeOfType<MultiPolygon>().Which.NumGeometries.Should().Be(2);
        act.Should().ThrowExactly<InvalidOperationException>();
    }

    [Fact]
    public void should_orient_shell_ccw_and_holes_cw_after_repair_when_simplify_polygon()
    {
        // given - invalid polygon with a spike and a hole
        var shell = Factory.CreateLinearRing([
            new Coordinate(0, 0),
            new Coordinate(10, 0),
            new Coordinate(10, 10),
            new Coordinate(5, 10),
            new Coordinate(5, 12),
            new Coordinate(5, 10),
            new Coordinate(0, 10),
            new Coordinate(0, 0),
        ]);
        var hole = Factory.CreateLinearRing([
            new Coordinate(2, 2),
            new Coordinate(8, 2),
            new Coordinate(8, 8),
            new Coordinate(2, 8),
            new Coordinate(2, 2),
        ]);
        var polygon = Factory.CreatePolygon(shell, [hole]);

        // when
        var simplified = polygon.Simplify();

        // then
        simplified.IsValid.Should().BeTrue();
        Orientation.IsCCW(simplified.Shell.CoordinateSequence).Should().BeTrue();
        simplified.Holes.Should().ContainSingle();
        Orientation.IsCCW(simplified.Holes[0].CoordinateSequence).Should().BeFalse();
    }

    [Fact]
    public void should_return_empty_unchanged_when_simplify_multipolygon()
    {
        // given
        var empty = Factory.CreateMultiPolygon([]);

        // when
        var result = empty.Simplify();

        // then
        ((object)result).Should().BeSameAs(empty);
    }

    private static Polygon _CreateCwPolygonWithCcwHole()
    {
        var shell = Factory.CreateLinearRing([
            new Coordinate(0, 0),
            new Coordinate(0, 10),
            new Coordinate(10, 10),
            new Coordinate(10, 0),
            new Coordinate(0, 0),
        ]);
        var hole = Factory.CreateLinearRing([
            new Coordinate(2, 2),
            new Coordinate(8, 2),
            new Coordinate(8, 8),
            new Coordinate(2, 8),
            new Coordinate(2, 2),
        ]);
        return Factory.CreatePolygon(shell, [hole]);
    }

    private static Polygon _CreateComplexPolygon()
    {
        // Create a polygon with many vertices (circle approximation)
        var coords = new List<Coordinate>();
        for (var i = 0; i < 36; i++)
        {
            var angle = i * 10 * Math.PI / 180;
            coords.Add(new Coordinate(Math.Cos(angle), Math.Sin(angle)));
        }

        // Close the ring
        coords.Add(coords[0].Copy());
        return Factory.CreatePolygon([.. coords]);
    }

    private static Polygon _CreateOffsetComplexPolygon(double offset)
    {
        // Create a polygon with many vertices offset from origin
        var coords = new List<Coordinate>();
        for (var i = 0; i < 36; i++)
        {
            var angle = i * 10 * Math.PI / 180;
            coords.Add(new Coordinate(offset + Math.Cos(angle), offset + Math.Sin(angle)));
        }

        // Close the ring
        coords.Add(coords[0].Copy());
        return Factory.CreatePolygon([.. coords]);
    }
}
