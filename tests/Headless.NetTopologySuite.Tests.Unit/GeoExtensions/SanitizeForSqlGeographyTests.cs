// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.NetTopologySuite;
using NetTopologySuite.Algorithm;
using NetTopologySuite.Geometries;

namespace Tests.GeoExtensions;

public sealed class SanitizeForSqlGeographyTests
{
    private static GeometryFactory Factory => GeoServices.GeometryFactory;

    [Fact]
    public void should_throw_for_null_geometry()
    {
        // given
        Geometry geometry = null!;

        // when
        var act = geometry.SanitizeForSqlGeography;

        // then
        act.Should().ThrowExactly<ArgumentNullException>();
    }

    [Fact]
    public void should_throw_for_empty_geometry()
    {
        // given
        var polygon = Factory.CreatePolygon();

        // when
        var act = polygon.SanitizeForSqlGeography;

        // then
        act.Should().ThrowExactly<InvalidOperationException>().WithMessage("*empty*");
    }

    [Fact]
    public void should_throw_for_wrong_srid()
    {
        // given
        var polygon = _CreatePolygonWithWrongSrid();

        // when
        var act = polygon.SanitizeForSqlGeography;

        // then
        act.Should().ThrowExactly<InvalidOperationException>().WithMessage("*SRID must be 4326*");
    }

    [Fact]
    public void should_throw_for_invalid_longitude_below_min()
    {
        // given
        var coords = new[]
        {
            new Coordinate(-181, 0),
            new Coordinate(-181, 1),
            new Coordinate(-180, 1),
            new Coordinate(-180, 0),
            new Coordinate(-181, 0),
        };
        var polygon = Factory.CreatePolygon(coords);

        // when
        var act = polygon.SanitizeForSqlGeography;

        // then
        act.Should().ThrowExactly<InvalidOperationException>().WithMessage("Invalid coordinate*");
    }

    [Fact]
    public void should_throw_for_invalid_longitude_above_max()
    {
        // given
        var coords = new[]
        {
            new Coordinate(180, 0),
            new Coordinate(181, 0),
            new Coordinate(181, 1),
            new Coordinate(180, 1),
            new Coordinate(180, 0),
        };
        var polygon = Factory.CreatePolygon(coords);

        // when
        var act = polygon.SanitizeForSqlGeography;

        // then
        act.Should().ThrowExactly<InvalidOperationException>().WithMessage("Invalid coordinate*");
    }

    [Fact]
    public void should_throw_for_invalid_latitude_below_min()
    {
        // given
        var coords = new[]
        {
            new Coordinate(0, -91),
            new Coordinate(1, -91),
            new Coordinate(1, -90),
            new Coordinate(0, -90),
            new Coordinate(0, -91),
        };
        var polygon = Factory.CreatePolygon(coords);

        // when
        var act = polygon.SanitizeForSqlGeography;

        // then
        act.Should().ThrowExactly<InvalidOperationException>().WithMessage("Invalid coordinate*");
    }

    [Fact]
    public void should_throw_for_invalid_latitude_above_max()
    {
        // given
        var coords = new[]
        {
            new Coordinate(0, 90),
            new Coordinate(1, 90),
            new Coordinate(1, 91),
            new Coordinate(0, 91),
            new Coordinate(0, 90),
        };
        var polygon = Factory.CreatePolygon(coords);

        // when
        var act = polygon.SanitizeForSqlGeography;

        // then
        act.Should().ThrowExactly<InvalidOperationException>().WithMessage("Invalid coordinate*");
    }

    [Fact]
    public void should_reduce_precision()
    {
        // given - ultra precision coordinates (many decimals)
        var coords = new[]
        {
            new Coordinate(0.123456789012, 0.123456789012),
            new Coordinate(1.123456789012, 0.123456789012),
            new Coordinate(1.123456789012, 1.123456789012),
            new Coordinate(0.123456789012, 1.123456789012),
            new Coordinate(0.123456789012, 0.123456789012),
        };
        var polygon = Factory.CreatePolygon(coords);

        // when
        var result = polygon.SanitizeForSqlGeography();

        // then - coordinates are snapped to the 1e6 grid (~6 decimals); full precision is gone.
        result
            .Coordinates.Should()
            .NotContain(c => Math.Abs(c.X - 0.123456789012) < 1e-9, "full-precision X must be reduced");
        result.Coordinates.Should().Contain(c => Math.Abs(c.X - 0.123457) < 1e-9, "X must snap to the 1e6 grid");
        result.Coordinates.Should().Contain(c => Math.Abs(c.X - 1.123457) < 1e-9);
    }

    [Fact]
    public void should_orient_polygon_ccw()
    {
        // given - clockwise polygon (incorrect for SQL Server)
        var cwPolygon = _CreateClockwiseSquare();
        Orientation.IsCCW(cwPolygon.Shell.CoordinateSequence).Should().BeFalse();

        // when
        var result = cwPolygon.SanitizeForSqlGeography();

        // then - should be CCW
        var resultPolygon = (Polygon)result;
        Orientation.IsCCW(resultPolygon.Shell.CoordinateSequence).Should().BeTrue();
    }

    [Fact]
    public void should_fix_invalid_geometry()
    {
        // given - self-intersecting polygon (figure-8 shape)
        var selfIntersecting = _CreateSelfIntersecting();
        selfIntersecting.IsValid.Should().BeFalse();

        // when
        var result = selfIntersecting.SanitizeForSqlGeography();

        // then
        result.IsValid.Should().BeTrue();
        result.IsEmpty.Should().BeFalse();
        var polygons = result.GetPolygonsOrEmpty().Cast<Polygon>().ToArray();
        polygons.Should().NotBeEmpty();
        foreach (var polygon in polygons)
        {
            Orientation.IsCCW(polygon.Shell.CoordinateSequence).Should().BeTrue();
            polygon.Holes.Should().AllSatisfy(h => Orientation.IsCCW(h.CoordinateSequence).Should().BeFalse());
        }
    }

    [Fact]
    public void should_orient_shell_ccw_and_holes_cw_for_valid_polygon_with_hole()
    {
        // given - valid polygon with CW shell and CCW hole (both opposite of SQL Server geography)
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
        var polygon = Factory.CreatePolygon(shell, [hole]);
        polygon.IsValid.Should().BeTrue();
        Orientation.IsCCW(polygon.Shell.CoordinateSequence).Should().BeFalse();
        Orientation.IsCCW(polygon.Holes[0].CoordinateSequence).Should().BeTrue();

        // when
        var result = polygon.SanitizeForSqlGeography();

        // then
        var oriented = result.Should().BeOfType<Polygon>().Which;
        oriented.IsValid.Should().BeTrue();
        Orientation.IsCCW(oriented.Shell.CoordinateSequence).Should().BeTrue();
        oriented.Holes.Should().ContainSingle();
        Orientation.IsCCW(oriented.Holes[0].CoordinateSequence).Should().BeFalse();
    }

    [Fact]
    public void should_orient_shell_ccw_and_holes_cw_after_repairing_invalid_polygon_with_hole()
    {
        // given - invalid polygon (shell spike) with a hole
        var polygon = _CreateSpikePolygonWithHole();
        polygon.IsValid.Should().BeFalse();

        // when
        var result = polygon.SanitizeForSqlGeography();

        // then
        var repaired = result.Should().BeOfType<Polygon>().Which;
        repaired.IsValid.Should().BeTrue();
        Orientation.IsCCW(repaired.Shell.CoordinateSequence).Should().BeTrue();
        repaired.Holes.Should().ContainSingle();
        Orientation.IsCCW(repaired.Holes[0].CoordinateSequence).Should().BeFalse();
    }

    [Fact]
    public void should_orient_repaired_multipolygon_and_collection_ccw()
    {
        // given - invalid MultiPolygon, whose members lie apart so that the repair cannot merge them, and
        // GeometryCollection containing a self-intersecting polygon
        var multiPolygon = Factory.CreateMultiPolygon([
            _CreateSpikePolygonWithHole(),
            _CreateClockwiseSquare(originX: 20),
        ]);
        multiPolygon.IsValid.Should().BeFalse();

        var collection = Factory.CreateGeometryCollection([
            _CreateSelfIntersecting(),
            Factory.CreatePoint(new Coordinate(5, 5)),
        ]);
        collection.IsValid.Should().BeFalse();

        // when
        var sanitizedMulti = multiPolygon.SanitizeForSqlGeography();
        var sanitizedCollection = collection.SanitizeForSqlGeography();

        // then
        sanitizedMulti.IsValid.Should().BeTrue();
        var repairedMulti = sanitizedMulti.Should().BeOfType<MultiPolygon>().Which;
        var multiPolygons = repairedMulti.Geometries.Cast<Polygon>().ToArray();
        multiPolygons.Should().HaveCount(2);
        multiPolygons.SelectMany(polygon => polygon.Holes).Should().ContainSingle();
        foreach (var polygon in multiPolygons)
        {
            Orientation.IsCCW(polygon.Shell.CoordinateSequence).Should().BeTrue();
            polygon.Holes.Should().AllSatisfy(h => Orientation.IsCCW(h.CoordinateSequence).Should().BeFalse());
        }

        sanitizedCollection.IsValid.Should().BeTrue();
        var collectionPolygons = sanitizedCollection.GetPolygonsOrEmpty().Cast<Polygon>().ToArray();
        collectionPolygons.Should().NotBeEmpty();
        foreach (var polygon in collectionPolygons)
        {
            Orientation.IsCCW(polygon.Shell.CoordinateSequence).Should().BeTrue();
            polygon.Holes.Should().AllSatisfy(h => Orientation.IsCCW(h.CoordinateSequence).Should().BeFalse());
        }
    }

    [Fact]
    public void should_throw_for_unfixable_geometry()
    {
        // given - degenerate collinear ring (no area; collapses to empty during repair)
        var coords = new[]
        {
            new Coordinate(0, 0),
            new Coordinate(1, 0),
            new Coordinate(2, 0),
            new Coordinate(1, 0),
            new Coordinate(0, 0),
        };
        var polygon = Factory.CreatePolygon(coords);
        polygon.IsValid.Should().BeFalse("input polygon should be invalid");

        // when
        var act = () => polygon.SanitizeForSqlGeography();

        // then
        act.Should().ThrowExactly<InvalidOperationException>();
    }

    [Fact]
    public void should_throw_when_precision_reduction_collapses_polygon_to_empty()
    {
        // given - polygon smaller than the 1e-6 geography grid snaps to a single point
        var coords = new[]
        {
            new Coordinate(0, 0),
            new Coordinate(1e-8, 0),
            new Coordinate(1e-8, 1e-8),
            new Coordinate(0, 1e-8),
            new Coordinate(0, 0),
        };
        var polygon = Factory.CreatePolygon(coords);

        // when
        var act = () => polygon.SanitizeForSqlGeography();

        // then
        act.Should().ThrowExactly<InvalidOperationException>();
    }

    [Fact]
    public void should_accept_valid_polygon()
    {
        // given
        var polygon = _CreateSquare();

        // when
        var result = polygon.SanitizeForSqlGeography();

        // then
        result.IsValid.Should().BeTrue();
        result.SRID.Should().Be(GeoConstants.GoogleMapsSrid);
    }

    [Fact]
    public void should_accept_boundary_coordinates()
    {
        // given - polygon at boundary coordinates
        var coords = new[]
        {
            new Coordinate(-180, -90),
            new Coordinate(180, -90),
            new Coordinate(180, 90),
            new Coordinate(-180, 90),
            new Coordinate(-180, -90),
        };
        var polygon = Factory.CreatePolygon(coords);

        // when
        var result = polygon.SanitizeForSqlGeography();

        // then
        result.IsValid.Should().BeTrue();
    }

    #region Helpers

    private static Polygon _CreateSquare(double size = 1.0, double originX = 0, double originY = 0)
    {
        var coords = new[]
        {
            new Coordinate(originX, originY),
            new Coordinate(originX + size, originY),
            new Coordinate(originX + size, originY + size),
            new Coordinate(originX, originY + size),
            new Coordinate(originX, originY),
        };
        return Factory.CreatePolygon(coords);
    }

    private static Polygon _CreateClockwiseSquare(double originX = 0)
    {
        // CW orientation (shell should be CCW for SQL Server)
        var coords = new[]
        {
            new Coordinate(originX, 0),
            new Coordinate(originX, 1),
            new Coordinate(originX + 1, 1),
            new Coordinate(originX + 1, 0),
            new Coordinate(originX, 0),
        };
        return Factory.CreatePolygon(coords);
    }

    private static Polygon _CreateSpikePolygonWithHole()
    {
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
        return Factory.CreatePolygon(shell, [hole]);
    }

    private static Polygon _CreateSelfIntersecting()
    {
        // Figure-8 shape (self-intersecting)
        var coords = new[]
        {
            new Coordinate(0, 0),
            new Coordinate(1, 1),
            new Coordinate(1, 0),
            new Coordinate(0, 1),
            new Coordinate(0, 0),
        };
        return Factory.CreatePolygon(coords);
    }

    private static Polygon _CreatePolygonWithWrongSrid()
    {
        var factory = new GeometryFactory(new PrecisionModel(), 0);
        return factory.CreatePolygon([
            new Coordinate(0, 0),
            new Coordinate(1, 0),
            new Coordinate(1, 1),
            new Coordinate(0, 1),
            new Coordinate(0, 0),
        ]);
    }

    #endregion
}
