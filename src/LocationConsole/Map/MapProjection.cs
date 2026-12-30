using LocationConsole.Core;
using Mapsui;
using Mapsui.Projections;

namespace LocationConsole.Map;

/// <summary>地図座標（EPSG:3857、メートル）と緯度・経度の変換。Mapsui の「経度・緯度」順はここだけで扱う。</summary>
public static class MapProjection
{
    public static MPoint ToMap(GeoCoordinate c)
    {
        var (x, y) = SphericalMercator.FromLonLat(c.Longitude, c.Latitude);
        return new MPoint(x, y);
    }

    public static bool TryToGeo(MPoint p, out GeoCoordinate c)
    {
        var (longitude, latitude) = SphericalMercator.ToLonLat(p.X, p.Y);
        // 日付変更線をまたいで表示しているとき、経度は ±180 度を超える。
        if (Math.Abs(longitude) > 180)
            longitude = Math.IEEERemainder(longitude, 360);
        return GeoCoordinate.TryCreate(latitude, longitude, out c);
    }
}
