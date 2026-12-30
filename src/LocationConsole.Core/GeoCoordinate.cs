namespace LocationConsole.Core;

/// <summary>WGS 84 の緯度・経度（十進度）。範囲内の有限値だけを保持する。</summary>
public readonly record struct GeoCoordinate
{
    /// <summary>Web メルカトルの地図に表示できる緯度の上限。</summary>
    public const double MaxDisplayLatitude = 85.051129;

    private GeoCoordinate(double latitude, double longitude) => (Latitude, Longitude) = (latitude, longitude);

    public double Latitude { get; }

    public double Longitude { get; }

    /// <summary>有効な座標でも、極に近いと地図には表示できない。</summary>
    public bool IsDisplayable => Math.Abs(Latitude) <= MaxDisplayLatitude;

    public static bool TryCreate(double latitude, double longitude, out GeoCoordinate value)
    {
        // NaN との比較は常に false なので、有限値の確認も兼ねる。
        var valid = latitude is >= -90 and <= 90 && longitude is >= -180 and <= 180;
        value = valid ? new GeoCoordinate(latitude, longitude) : default;
        return valid;
    }
}
