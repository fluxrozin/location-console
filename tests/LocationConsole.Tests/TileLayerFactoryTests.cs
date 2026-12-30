using BruTile;
using LocationConsole.Map;

namespace LocationConsole.Tests;

public class TileLayerFactoryTests
{
    private readonly FakeTileServer _server = new(_ => FakeTileServer.Image([1]));

    [Fact]
    public void Layer_CarriesAttribution()
    {
        using var layer = TileLayerFactory.Create(TileProvider.OpenStreetMap, new HttpClient(_server));
        Assert.Equal("© OpenStreetMap contributors", layer.Attribution.Text);
        Assert.Equal("https://www.openstreetmap.org/copyright", layer.Attribution.Url);
        Assert.Equal(19, layer.TileSource.Schema.Resolutions.Keys.Max());
    }

    [Fact]
    public async Task Request_IdentifiesTheApp()
    {
        var client = new HttpClient(_server);
        using var layer = TileLayerFactory.Create(TileProvider.OpenStreetMap, client);
        var source = Assert.IsAssignableFrom<IHttpTileSource>(layer.TileSource);
        var tile = source.Schema.GetTileInfos(source.Schema.Extent, 0).Single();
        await source.GetTileAsync(client, tile, TestContext.Current.CancellationToken);

        var request = Assert.Single(_server.Requests);
        Assert.Equal("https://tile.openstreetmap.org/0/0/0.png", request.RequestUri!.ToString());
        Assert.Equal("LocationConsole/0.1.0 (+https://github.com/fluxrozin/location-console)", request.Headers.UserAgent.ToString());
        Assert.Null(request.Headers.Referrer);
        Assert.Null(request.Headers.CacheControl);
        Assert.Empty(request.Headers.Pragma);
    }
}
