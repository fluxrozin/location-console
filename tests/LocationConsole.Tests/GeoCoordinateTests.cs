using LocationConsole.Core;

namespace LocationConsole.Tests;

public class GeoCoordinateTests
{
    [Theory]
    [InlineData(90.0001, 0)]
    [InlineData(-90.0001, 0)]
    [InlineData(0, 180.0001)]
    [InlineData(0, -180.0001)]
    [InlineData(double.NaN, 0)]
    [InlineData(0, double.NaN)]
    [InlineData(double.PositiveInfinity, 0)]
    [InlineData(0, double.NegativeInfinity)]
    [InlineData(139.767125, 35.681236)]
    public void InvalidValues_AreRejected(double latitude, double longitude) =>
        Assert.False(GeoCoordinate.TryCreate(latitude, longitude, out _));

    [Theory]
    [InlineData(90, 180)]
    [InlineData(-90, -180)]
    [InlineData(0, 0)]
    public void Limits_AreAccepted(double latitude, double longitude)
    {
        Assert.True(GeoCoordinate.TryCreate(latitude, longitude, out var c));
        Assert.Equal((latitude, longitude), (c.Latitude, c.Longitude));
    }

    [Theory]
    [InlineData(85.05, true)]
    [InlineData(-85.05, true)]
    [InlineData(85.06, false)]
    [InlineData(-85.06, false)]
    public void OnlyMercatorRange_IsDisplayable(double latitude, bool expected)
    {
        Assert.True(GeoCoordinate.TryCreate(latitude, 0, out var c));
        Assert.Equal(expected, c.IsDisplayable);
    }
}
