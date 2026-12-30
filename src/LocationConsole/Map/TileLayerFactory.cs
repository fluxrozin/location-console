using BruTile;
using BruTile.Predefined;
using BruTile.Web;
using Mapsui.Tiling.Fetcher;
using Mapsui.Tiling.Layers;

namespace LocationConsole.Map;

public static class TileLayerFactory
{
    /// <summary>OSM の利用方針が求める、アプリ固有の識別名と連絡先。</summary>
    public static string UserAgent { get; } =
        $"LocationConsole/{typeof(TileLayerFactory).Assembly.GetName().Version!.ToString(3)} (+https://github.com/fluxrozin/location-console)";

    public static TileLayer Create(TileProvider provider, HttpClient client)
    {
        var source = new HttpTileSource(
            new GlobalSphericalMercator(YAxis.OSM, 0, provider.MaxZoom),
            provider.UrlTemplate,
            attribution: new BruTile.Attribution(provider.AttributionText, provider.AttributionUrl),
            configureHttpRequestMessage: r => r.Headers.TryAddWithoutValidation("User-Agent", UserAgent));

        // 既定の戦略は広域のズームも取得する。表示中のズームだけに絞る。
        return new TileLayer(source, dataFetchStrategy: new MinimalDataFetchStrategy(), httpClient: client)
        {
            Name = "Tiles",
        };
    }
}
