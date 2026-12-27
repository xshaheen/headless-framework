// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.NetTopologySuite;
using NetTopologySuite.Algorithm;
using NetTopologySuite.Geometries;

namespace Tests.GeoExtensions;

public sealed class FixTests
{
    private static GeometryFactory Factory => GeoServices.GeometryFactory;

    [Fact]
    public void should_return_valid_geometry_unchanged_when_fix()
    {
        // given - valid square polygon
        var coords = new Coordinate[] { new(0, 0), new(1, 0), new(1, 1), new(0, 1), new(0, 0) };
        var polygon = Factory.CreatePolygon(coords);

        // when
        var result = polygon.Fix();

        // then - valid geometry returned as-is
        result.Should().BeSameAs(polygon);
    }

    [Fact]
    public void should_leave_ring_order_alone_when_fix_gets_valid_clockwise_polygon()
    {
        // given - valid, but with its shell the other way round than SQL Server geography expects
        var polygon = Factory.CreatePolygon([new(0, 0), new(0, 1), new(1, 1), new(1, 0), new(0, 0)]);

        // when
        var result = polygon.Fix(out var wasRepaired);

        // then - only a repaired geometry is oriented
        wasRepaired.Should().BeFalse();
        result.Should().BeSameAs(polygon);
    }

    [Fact]
    public void should_return_empty_geometry_unchanged_when_fix()
    {
        // given
        var empty = Factory.CreatePolygon();

        // when
        var result = empty.Fix();

        // then
        result.Should().BeSameAs(empty);
    }

    [Fact]
    public void should_fix_self_intersecting_polygon_with_buffer_when_fix()
    {
        // given - figure-8 self-intersecting polygon
        var polygon = _CreateSelfIntersecting();
        polygon.IsValid.Should().BeFalse();

        // when
        var result = polygon.Fix();

        // then - result should be valid and oriented CCW
        result.IsValid.Should().BeTrue();
        result.Should().NotBeSameAs(polygon);
        var polygons = result.GetPolygonsOrEmpty().Cast<Polygon>().ToArray();
        polygons.Should().NotBeEmpty();
        foreach (var repaired in polygons)
        {
            Orientation.IsCCW(repaired.Shell.CoordinateSequence).Should().BeTrue();
        }
    }

    [Fact]
    public void should_orient_shell_ccw_and_holes_cw_when_fix_repairs_polygon_with_hole()
    {
        // given - invalid polygon with spike and a hole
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
        polygon.IsValid.Should().BeFalse();

        // when
        var result = polygon.Fix(out var wasRepaired);

        // then
        wasRepaired.Should().BeTrue();
        var repaired = result.Should().BeOfType<Polygon>().Which;
        repaired.IsValid.Should().BeTrue();
        Orientation.IsCCW(repaired.Shell.CoordinateSequence).Should().BeTrue();
        repaired.Holes.Should().ContainSingle();
        Orientation.IsCCW(repaired.Holes[0].CoordinateSequence).Should().BeFalse();
    }

    [Fact]
    public void should_throw_argument_exception_when_fix_collapses_to_empty()
    {
        // given - degenerate collinear polygon with no area
        var collinear = Factory.CreatePolygon([
            new Coordinate(0, 0),
            new Coordinate(1, 0),
            new Coordinate(2, 0),
            new Coordinate(1, 0),
            new Coordinate(0, 0),
        ]);
        collinear.IsValid.Should().BeFalse();

        // when
        var act = () => collinear.Fix();

        // then
        act.Should().ThrowExactly<ArgumentException>();
    }

    [Fact]
    public void should_use_geometry_fixer_when_fix_buffer_fails()
    {
        // given - create a polygon with a spike (degenerate geometry that Buffer(0) may not fix)
        // This polygon has collinear points and a spike that makes it invalid
        var coords = new Coordinate[]
        {
            new(0, 0),
            new(2, 0),
            new(2, 2),
            new(1, 2),
            new(1, 3), // spike out
            new(1, 2), // spike back (duplicate point creates issue)
            new(0, 2),
            new(0, 0),
        };
        var polygon = Factory.CreatePolygon(coords);

        // when
        var result = polygon.Fix();

        // then - should still produce valid geometry
        result.IsValid.Should().BeTrue();
    }

    private static Polygon _CreateSelfIntersecting()
    {
        // Figure-8 (self-intersecting)
        var coords = new Coordinate[] { new(0, 0), new(1, 1), new(1, 0), new(0, 1), new(0, 0) };
        return Factory.CreatePolygon(coords);
    }
}
