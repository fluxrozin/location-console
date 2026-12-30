using System.Net;
using System.Net.Http.Headers;
using System.Text;
using LocationConsole.Map;
using Microsoft.Extensions.Time.Testing;

namespace LocationConsole.Tests;

public sealed class TileCacheHandlerTests : IDisposable
{
    private const string Url = "https://tiles.test/14/1/1.png";
    private const string OtherUrl = "https://tiles.test/14/2/2.png";
    private static readonly byte[] Png = [0x89, 0x50, 0x4E, 0x47, 1, 2, 3, 4];

    private readonly string _directory = Directory.CreateTempSubdirectory("lc-tiles-").FullName;
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 30, 0, 0, 0, TimeSpan.Zero));
    private readonly FakeTileServer _server = new(_ => FakeTileServer.Image(Png, MaxAge(3600)));

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    private static Action<HttpResponseMessage> MaxAge(int seconds) =>
        r => r.Headers.CacheControl = new CacheControlHeaderValue { MaxAge = TimeSpan.FromSeconds(seconds) };

    private TileCacheHandler NewHandler(long maxBytes = 1_000_000) => new(_directory, maxBytes, _time, _server);

    private HttpClient NewClient(long maxBytes = 1_000_000) => new(NewHandler(maxBytes));

    private static async Task<byte[]> Bytes(HttpClient client, string url = Url) =>
        await client.GetByteArrayAsync(url, TestContext.Current.CancellationToken);

    private static async Task<HttpStatusCode> Status(HttpClient client, string url = Url)
    {
        using var response = await client.GetAsync(url, TestContext.Current.CancellationToken);
        return response.StatusCode;
    }

    [Fact]
    public async Task FreshTile_IsServedFromDisk()
    {
        Assert.Equal(Png, await Bytes(NewClient()));
        _time.Advance(TimeSpan.FromMinutes(59));
        Assert.Equal(Png, await Bytes(NewClient()));
        Assert.Single(_server.Requests);
    }

    [Fact]
    public async Task ExpiresHeader_IsHonoured()
    {
        _server.Respond = _ => FakeTileServer.Image(Png, r => r.Content.Headers.Expires = _time.GetUtcNow().AddHours(2));
        var client = NewClient();
        await Bytes(client);
        _time.Advance(TimeSpan.FromMinutes(119));
        await Bytes(client);
        Assert.Single(_server.Requests);
        _time.Advance(TimeSpan.FromMinutes(2));
        await Bytes(client);
        Assert.Equal(2, _server.Requests.Count);
    }

    [Fact]
    public async Task NoCacheHeaders_KeepsSevenDays()
    {
        _server.Respond = _ => FakeTileServer.Image(Png);
        var client = NewClient();
        await Bytes(client);
        _time.Advance(new TimeSpan(6, 23, 0, 0));
        await Bytes(client);
        Assert.Single(_server.Requests);
        _time.Advance(new TimeSpan(0, 1, 1, 0));
        await Bytes(client);
        Assert.Equal(2, _server.Requests.Count);
    }

    [Fact]
    public async Task ExpiredTile_IsRevalidated()
    {
        var modified = new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);
        _server.Respond = _ => FakeTileServer.Image(Png, r =>
        {
            MaxAge(60)(r);
            r.Headers.ETag = new EntityTagHeaderValue("\"abc\"");
            r.Content.Headers.LastModified = modified;
        });
        var client = NewClient();
        await Bytes(client);

        _time.Advance(TimeSpan.FromMinutes(2));
        _server.Respond = _ =>
        {
            var r = new HttpResponseMessage(HttpStatusCode.NotModified);
            MaxAge(3600)(r);
            return r;
        };
        Assert.Equal(Png, await Bytes(client));
        Assert.Equal("\"abc\"", _server.Requests[1].Headers.IfNoneMatch.ToString());
        Assert.Equal(modified, _server.Requests[1].Headers.IfModifiedSince);

        _time.Advance(TimeSpan.FromMinutes(30));
        Assert.Equal(Png, await Bytes(client));
        Assert.Equal(2, _server.Requests.Count);
    }

    [Fact]
    public async Task NoStore_IsNotSaved()
    {
        _server.Respond = _ => FakeTileServer.Image(Png, r => r.Headers.CacheControl = new() { NoStore = true });
        var client = NewClient();
        Assert.Equal(Png, await Bytes(client));
        await Bytes(client);
        Assert.Equal(2, _server.Requests.Count);
        Assert.Empty(Directory.GetFiles(_directory));
    }

    [Fact]
    public async Task ConcurrentRequests_AreMerged()
    {
        var gate = new TaskCompletionSource();
        _server.Gate = gate.Task;
        var client = NewClient();
        using var cancelled = new CancellationTokenSource();
        var first = client.GetByteArrayAsync(Url, cancelled.Token);
        var others = Enumerable.Range(0, 4).Select(_ => Bytes(client)).ToArray();
        await cancelled.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        gate.SetResult();
        Assert.All(await Task.WhenAll(others), b => Assert.Equal(Png, b));
        Assert.Single(_server.Requests);
    }

    [Fact]
    public async Task TooManyRequests_StopsAllRequests()
    {
        _server.Respond = _ =>
        {
            var r = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
            r.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(120));
            return r;
        };
        var handler = NewHandler();
        var client = new HttpClient(handler);
        Assert.Equal(HttpStatusCode.TooManyRequests, await Status(client));
        Assert.Equal(_time.GetUtcNow().AddSeconds(120), handler.BlockedUntil);

        _server.Respond = _ => FakeTileServer.Image(Png, MaxAge(3600));
        _time.Advance(TimeSpan.FromSeconds(119));
        Assert.Equal(HttpStatusCode.ServiceUnavailable, await Status(client, OtherUrl));
        Assert.Single(_server.Requests);

        _time.Advance(TimeSpan.FromSeconds(2));
        Assert.Equal(Png, await Bytes(client, OtherUrl));
        Assert.Null(handler.BlockedUntil);
    }

    [Fact]
    public async Task Forbidden_BlocksFiveMinutes()
    {
        _server.Respond = _ => new HttpResponseMessage(HttpStatusCode.Forbidden);
        var handler = NewHandler();
        var changes = 0;
        handler.BlockedChanged += (_, _) => changes++;
        var client = new HttpClient(handler);
        await Status(client);
        Assert.Equal(_time.GetUtcNow().AddMinutes(5), handler.BlockedUntil);
        Assert.Equal(1, changes);

        _server.Respond = _ => FakeTileServer.Image(Png, MaxAge(3600));
        handler.ResetBlock();
        Assert.Null(handler.BlockedUntil);
        Assert.Equal(2, changes);
        Assert.Equal(Png, await Bytes(client));
    }

    [Fact]
    public async Task BlockedOrOffline_ServesStaleTile()
    {
        var client = NewClient();
        await Bytes(client);
        _time.Advance(TimeSpan.FromHours(2));

        _server.Respond = _ => throw new HttpRequestException("offline");
        Assert.Equal(Png, await Bytes(client));

        _server.Respond = _ => new HttpResponseMessage(HttpStatusCode.TooManyRequests);
        Assert.Equal(Png, await Bytes(client));
        Assert.Equal(Png, await Bytes(client));
        Assert.Equal(3, _server.Requests.Count);
    }

    [Fact]
    public async Task OfflineWithoutCache_Fails()
    {
        _server.Respond = _ => throw new HttpRequestException("offline");
        await Assert.ThrowsAsync<HttpRequestException>(() => Bytes(NewClient()));
    }

    [Fact]
    public async Task HtmlResponse_IsNotCached()
    {
        _server.Respond = _ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("<html>login</html>", Encoding.UTF8, "text/html"),
        };
        var client = NewClient();
        Assert.Equal(HttpStatusCode.BadGateway, await Status(client));
        Assert.Empty(Directory.GetFiles(_directory));

        _server.Respond = _ => FakeTileServer.Image(Png, MaxAge(3600));
        Assert.Equal(Png, await Bytes(client));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CorruptCacheFile_IsRefetched(bool truncate)
    {
        var client = NewClient();
        await Bytes(client);
        var file = Assert.Single(Directory.GetFiles(_directory));
        var content = await File.ReadAllBytesAsync(file, TestContext.Current.CancellationToken);
        await File.WriteAllBytesAsync(
            file, truncate ? content[..^3] : [1, 2, 3], TestContext.Current.CancellationToken);

        Assert.Equal(Png, await Bytes(client));
        Assert.Equal(2, _server.Requests.Count);
        Assert.Equal(Png, await Bytes(client));
        Assert.Equal(2, _server.Requests.Count);
    }

    [Fact]
    public async Task OverLimit_RemovesOldestFirst()
    {
        _server.Respond = _ => FakeTileServer.Image(new byte[10_000], MaxAge(360_000));
        var client = NewClient(maxBytes: 25_000);
        string[] urls = ["https://tiles.test/a", "https://tiles.test/b", "https://tiles.test/c"];
        await Bytes(client, urls[0]);
        _time.Advance(TimeSpan.FromMinutes(1));
        await Bytes(client, urls[1]);
        _time.Advance(TimeSpan.FromMinutes(1));
        await Bytes(client, urls[0]); // a を使い直すので、最も古いのは b
        _time.Advance(TimeSpan.FromMinutes(1));
        await Bytes(client, urls[2]);
        Assert.Equal(3, _server.Requests.Count);

        await Bytes(client, urls[0]);
        await Bytes(client, urls[2]);
        Assert.Equal(3, _server.Requests.Count);
        await Bytes(client, urls[1]);
        Assert.Equal(4, _server.Requests.Count);
    }

    [Fact]
    public async Task InvalidExpires_WithFastServerClock_IsExpired()
    {
        _server.Respond = _ => FakeTileServer.Image(Png, r =>
        {
            r.Headers.Date = _time.GetUtcNow().AddSeconds(30);
            r.Content.Headers.TryAddWithoutValidation("Expires", "0");
        });
        var client = NewClient();
        Assert.Equal(Png, await Bytes(client));
        Assert.Equal(Png, await Bytes(client));
        Assert.Equal(2, _server.Requests.Count);
    }

    [Fact]
    public async Task LaterRejection_KeepsLongerBlock()
    {
        var gate = new TaskCompletionSource();
        _server.Gate = gate.Task;
        var handler = NewHandler();
        var client = new HttpClient(handler);
        _server.Respond = r =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
            if (r.RequestUri!.AbsoluteUri == Url)
                response.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromHours(1));
            else
                SpinWait.SpinUntil(() => handler.BlockedUntil is not null, 2000);
            return response;
        };
        var both = Task.WhenAll(Status(client), Status(client, OtherUrl));
        SpinWait.SpinUntil(() => _server.Requests.Count == 2, 2000);
        gate.SetResult();
        await both;
        Assert.Equal(_time.GetUtcNow().AddHours(1), handler.BlockedUntil);
    }

    [Fact]
    public async Task LockedFile_DoesNotStopTrimming()
    {
        _server.Respond = _ => FakeTileServer.Image(new byte[10_000], MaxAge(360_000));
        var client = NewClient(maxBytes: 25_000);
        await Bytes(client, "https://tiles.test/a");
        var oldest = Assert.Single(Directory.GetFiles(_directory));
        _time.Advance(TimeSpan.FromMinutes(1));
        await Bytes(client, "https://tiles.test/b");
        using (new FileStream(oldest, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            _time.Advance(TimeSpan.FromMinutes(1));
            await Bytes(client, "https://tiles.test/c");
        }

        Assert.True(File.Exists(oldest));
        Assert.Equal(2, Directory.GetFiles(_directory).Length);
    }

    [Fact]
    public async Task LeftoverTempFile_IsRemovedAtStart()
    {
        var temporary = Path.Combine(_directory, "a.tile.x.tmp");
        var old = Path.Combine(_directory, "old.tile");
        await File.WriteAllBytesAsync(temporary, new byte[50_000], TestContext.Current.CancellationToken);
        await File.WriteAllBytesAsync(old, new byte[20_000], TestContext.Current.CancellationToken);
        File.SetLastWriteTimeUtc(old, _time.GetUtcNow().UtcDateTime.AddDays(-1));

        _server.Respond = _ => FakeTileServer.Image(new byte[10_000], MaxAge(3600));
        await Bytes(NewClient(maxBytes: 25_000));
        Assert.False(File.Exists(temporary));
        Assert.False(File.Exists(old));
        Assert.Single(Directory.GetFiles(_directory));
    }
}
