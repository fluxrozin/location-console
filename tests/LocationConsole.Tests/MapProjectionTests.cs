using LocationConsole.Core;
using LocationConsole.Map;
using Mapsui;

namespace LocationConsole.Tests;

public class MapProjectionTests
{
    [Theory]
    [InlineData(35.681236, 139.767125)]
    [InlineData(-33.8568, 151.2153)]
    [InlineData(40.690008, -74.045843)]
    [InlineData(-22.9519, -43.2105)]
    [InlineData(0, 0)]
    public void RoundTrip(double latitude, double longitude)
    {
        Assert.True(GeoCoordinate.TryCreate(latitude, longitude, out var c));
        Assert.True(MapProjection.TryToGeo(MapProjection.ToMap(c), out var back));
        Assert.Equal(latitude, back.Latitude, 1e-6);
        Assert.Equal(longitude, back.Longitude, 1e-6);
    }

    [Fact]
    public void MapX_IsLongitude()
    {
        GeoCoordinate.TryCreate(0, 90, out var c);
        var p = MapProjection.ToMap(c);
        Assert.Equal(10018754.17, p.X, 0.01);
        Assert.Equal(0, p.Y, 0.01);
    }

    [Theory]
    [InlineData(21150703.25, -170)]
    [InlineData(-21150703.25, 170)]
    public void CrossingDateLine_IsNormalised(double x, double expectedLongitude)
    {
        Assert.True(MapProjection.TryToGeo(new MPoint(x, 0), out var c));
        Assert.Equal(expectedLongitude, c.Longitude, 1e-6);
    }

    [Fact]
    public void NonFinitePoint_IsRejected() =>
        Assert.False(MapProjection.TryToGeo(new MPoint(double.NaN, 0), out _));
}
