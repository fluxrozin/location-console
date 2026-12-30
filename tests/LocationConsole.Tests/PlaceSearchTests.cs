using System.Net;
using System.Text;
using LocationConsole.Core.Search;
using Microsoft.Extensions.Time.Testing;

namespace LocationConsole.Tests;

public sealed class PlaceSearchTests
{
    private const string PhotonStation = """
        {"features":[
          {"geometry":{"type":"Point","coordinates":[139.767125,35.681236]},
           "properties":{"name":"東京駅","countrycode":"JP","country":"日本","state":"東京都","city":"千代田区","street":"丸の内"}},
          {"geometry":{"type":"Point","coordinates":[139.767125,35.681236]},
           "properties":{"name":"東京駅","countrycode":"JP","country":"日本","state":"東京都","city":"千代田区","street":"丸の内"}},
          {"geometry":{"type":"Point","coordinates":[999,35]},"properties":{"name":"壊れた座標"}},
          {"geometry":{"type":"Point","coordinates":[151.2153,-33.8568]},
           "properties":{"housenumber":"2","street":"Macquarie Street","city":"Sydney","country":"Australia"}}
        ]}
        """;

    private const string GsiAddress = """
        [{"geometry":{"coordinates":[139.767242,35.681252],"type":"Point"},"type":"Feature",
          "properties":{"addressCode":"","title":"東京都千代田区丸の内一丁目９番"}}]
        """;

    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 30, 0, 0, 0, TimeSpan.Zero));
    private readonly Dictionary<string, Func<HttpResponseMessage>> _hosts = new()
    {
        ["photon.komoot.io"] = () => Json("""{"features":[]}"""),
        ["msearch.gsi.go.jp"] = () => Json("[]"),
    };
    private readonly FakeTileServer _server;
    private readonly PlaceSearch _search;

    public PlaceSearchTests()
    {
        _server = new FakeTileServer(r => _hosts[r.RequestUri!.Host]());
        _search = new PlaceSearch(new HttpClient(_server), "LocationConsole/0.1.0", _time);
    }

    [Theory]
    [InlineData("35.681236，139.767125")]
    [InlineData("３５.６８１２３６, １３９.７６７１２５")]
    [InlineData("35.681236N, 139.767125E")]
    [InlineData("35.681236, 139.767125, 15")]
    [InlineData("北緯35.681236度 東経139.767125度")]
    [InlineData("35°40'52\"N 139°46'1\"E")]
    [InlineData("35度40分52秒、139度46分1秒")]
    public async Task CoordinateLikeText_IsNotSentOutside(string query)
    {
        var result = await Search(query);
        Assert.Empty(result.Places);
        Assert.Contains("35.681236, 139.767125", result.Attribution);
        Assert.Empty(Hosts);
    }

    [Theory]
    [InlineData("丸の内1-9-1")]
    [InlineData("100-0005")]
    [InlineData("カフェ 3.14")]
    [InlineData("度会町")]
    public async Task PlaceNamesWithNumbers_AreStillSearched(string query)
    {
        await Search(query);
        Assert.NotEmpty(Hosts);
    }

    private static HttpResponseMessage Json(string body) =>
        new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private string[] Hosts => [.. _server.Requests.Select(r => r.RequestUri!.Host)];

    /// <summary>毎秒 1 件の制限で待つ分も、偽の時計を進めて終わらせる。</summary>
    private async Task<PlaceSearchResult> Search(string query)
    {
        var search = _search.SearchAsync(query, TestContext.Current.CancellationToken);
        for (var i = 0; i < 200 && !search.IsCompleted; i++)
        {
            await Task.Delay(5, TestContext.Current.CancellationToken);
            _time.Advance(TimeSpan.FromMilliseconds(100));
        }

        return await search;
    }

    [Fact]
    public async Task PlaceName_ComesFromPhoton()
    {
        _hosts["photon.komoot.io"] = () => Json(PhotonStation);
        var result = await Search("  東京駅 ");
        Assert.Equal(["photon.komoot.io"], Hosts);
        Assert.False(result.IsTypedCoordinate);
        Assert.Equal(2, result.Places.Count); // 重複と範囲外の座標は除く
        Assert.Equal(("東京駅", "東京都 千代田区 丸の内"), (result.Places[0].Name, result.Places[0].Detail));
        Assert.Equal(35.681236, result.Places[0].Coordinate.Latitude);
        Assert.Equal(139.767125, result.Places[0].Coordinate.Longitude);
        Assert.Equal("Macquarie Street 2", result.Places[1].Name);
        Assert.Contains("© OpenStreetMap contributors", result.Attribution);
    }

    [Fact]
    public async Task Request_IsEncodedAndIdentifiesTheApp()
    {
        await Search("A&B 駅");
        var request = _server.Requests[0];
        Assert.Contains("q=A%26B%20%E9%A7%85&", request.RequestUri!.AbsoluteUri);
        Assert.Equal("https", request.RequestUri.Scheme);
        Assert.Equal("LocationConsole/0.1.0", request.Headers.UserAgent.ToString());
        Assert.Null(request.Headers.Referrer);
    }

    [Fact]
    public async Task NothingInPhoton_FallsBackToGsi()
    {
        _hosts["msearch.gsi.go.jp"] = () => Json(GsiAddress);
        var result = await Search("丸の内の住所");
        Assert.Equal(["photon.komoot.io", "msearch.gsi.go.jp"], Hosts);
        Assert.Equal("東京都千代田区丸の内一丁目９番", Assert.Single(result.Places).Name);
        Assert.Contains("国土地理院", result.Attribution);
        Assert.DoesNotContain("OpenStreetMap", result.Attribution);
    }

    [Theory]
    [InlineData("東京都千代田区丸の内1丁目9-1")]
    [InlineData("千代田区丸の内１−９−１")]
    public async Task JapaneseAddress_AsksGsiFirst(string address)
    {
        _hosts["msearch.gsi.go.jp"] = () => Json(GsiAddress);
        await Search(address);
        Assert.Equal(["msearch.gsi.go.jp"], Hosts);
    }

    [Theory]
    [InlineData("35.681236, 139.767125", 35.681236, 139.767125)]
    [InlineData("-33.8568 151.2153", -33.8568, 151.2153)]
    [InlineData("(35.5, -120)", 35.5, -120)]
    public async Task Coordinates_AreNotSentAnywhere(string text, double latitude, double longitude)
    {
        var result = await Search(text);
        Assert.True(result.IsTypedCoordinate);
        var place = Assert.Single(result.Places);
        Assert.Equal((latitude, longitude), (place.Coordinate.Latitude, place.Coordinate.Longitude));
        Assert.Empty(_server.Requests);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("139.767125, 35.681236")]
    public async Task EmptyOrOutOfRange_SendsNothing(string text)
    {
        Assert.Empty((await Search(text)).Places);
        Assert.Empty(_server.Requests);
    }

    [Fact]
    public async Task SameQuery_IsAnsweredFromMemory()
    {
        _hosts["photon.komoot.io"] = () => Json(PhotonStation);
        await Search("東京駅");
        Assert.Equal(2, (await Search("東京駅")).Places.Count);
        Assert.Single(_server.Requests);
    }

    [Fact]
    public async Task Requests_AreAtLeastOneSecondApart()
    {
        _hosts["photon.komoot.io"] = () => Json(PhotonStation);
        await _search.SearchAsync("東京駅", TestContext.Current.CancellationToken);
        var second = _search.SearchAsync("大阪駅", TestContext.Current.CancellationToken);
        _time.Advance(TimeSpan.FromMilliseconds(900));
        await Task.Delay(50, TestContext.Current.CancellationToken);
        Assert.Single(_server.Requests);
        _time.Advance(TimeSpan.FromMilliseconds(200));
        await second.WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
        Assert.Equal(2, _server.Requests.Count);
    }

    [Fact]
    public async Task PhotonDown_StillUsesGsi()
    {
        _hosts["photon.komoot.io"] = () => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
        _hosts["msearch.gsi.go.jp"] = () => Json(GsiAddress);
        Assert.Single((await Search("丸の内")).Places);
    }

    [Theory]
    [InlineData(HttpStatusCode.TooManyRequests, "")]
    [InlineData(HttpStatusCode.OK, "<html>login</html>")]
    [InlineData(HttpStatusCode.OK, """{"unexpected":true}""")]
    public async Task ServiceFailure_IsNotReportedAsNoResults(HttpStatusCode status, string body)
    {
        _hosts["photon.komoot.io"] = () => new HttpResponseMessage(status) { Content = new StringContent(body) };
        await Assert.ThrowsAsync<PlaceSearchException>(() => Search("東京駅"));

        _hosts["photon.komoot.io"] = () => Json(PhotonStation); // 失敗は記憶しない
        Assert.Equal(2, (await Search("東京駅")).Places.Count);
    }

    [Fact]
    public async Task CancelledSearch_IsNotAFailure()
    {
        _server.Gate = new TaskCompletionSource().Task;
        using var cancel = new CancellationTokenSource();
        var search = _search.SearchAsync("東京駅", cancel.Token);
        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => search);
    }
}
