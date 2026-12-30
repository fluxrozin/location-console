namespace LocationConsole.Map;

/// <summary>地図の配信元。URL を変えるときは、出典も必ず一緒に変える。</summary>
public sealed record TileProvider(string UrlTemplate, string AttributionText, string AttributionUrl, int MaxZoom)
{
    public static TileProvider OpenStreetMap { get; } = new(
        "https://tile.openstreetmap.org/{z}/{x}/{y}.png",
        "© OpenStreetMap contributors",
        "https://www.openstreetmap.org/copyright",
        19);
}
