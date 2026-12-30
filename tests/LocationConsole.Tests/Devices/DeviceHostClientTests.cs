using System.Globalization;
using System.IO.Pipelines;
using System.Text;
using System.Text.Json;
using LocationConsole.Core;
using LocationConsole.Core.Devices;
using Microsoft.Extensions.Time.Testing;

namespace LocationConsole.Tests.Devices;

public sealed class DeviceHostClientTests : IAsyncDisposable
{
    private static readonly CancellationToken Ct = TestContext.Current.CancellationToken;
    private readonly Pipe _toHost = new();
    private readonly Pipe _fromHost = new();
    private readonly FakeTimeProvider _time = new();
    private readonly StreamReader _requests;
    private readonly DeviceHostClient _client;
    private int _exited;

    public DeviceHostClientTests()
    {
        _requests = new StreamReader(_toHost.Reader.AsStream(), new UTF8Encoding(false));
        _client = new DeviceHostClient(_toHost.Writer.AsStream(), _fromHost.Reader.AsStream(), _time);
        _client.Exited += () => Interlocked.Increment(ref _exited);
        _client.Start();
    }

    public async ValueTask DisposeAsync() => await _client.DisposeAsync();

    [Fact]
    public async Task Responses_AreMatchedById()
    {
        var first = _client.OpenAsync("d1", pair: false, Ct);
        var second = _client.ClearAsync("s9", Ct);
        var (a, b) = (await Request(), await Request());
        await Reply(Answer(Id(b), """{"ok":true,"result":{"sessionId":"s9","status":"clear_sent"}}"""));
        await second.WaitAsync(TimeSpan.FromSeconds(5), Ct);
        Assert.False(first.IsCompleted);
        await Reply(Answer(Id(a), """{"ok":true,"result":{"sessionId":"s1","device":{"deviceId":"d1","fingerprint":"f","name":null,"model":"M","iosVersion":"18.6"}}}"""));
        var connection = await first.WaitAsync(TimeSpan.FromSeconds(5), Ct);
        Assert.Equal(new DeviceConnection("s1", new DeviceInfo("d1", "f", null, "M", "18.6")), connection);
        Assert.Equal("device.open", a.GetProperty("method").GetString());
        Assert.False(a.GetProperty("params").GetProperty("pair").GetBoolean());
    }

    [Fact]
    public async Task DuplicateUnknownAndBrokenLines_AreIgnored()
    {
        await Reply("{");
        await Reply("[]");
        await Reply("""{"id":999,"ok":true,"result":{}}""");
        await Reply("""{"event":"future"}""");
        await Reply("""{"event":"device.listChanged","devices":[{}]}""");
        await Reply(new string('x', 3_000_000));
        var first = _client.ClearAsync("s1", Ct);
        var ok = Answer(Id(await Request()), """{"ok":true,"result":{"sessionId":"s1","status":"clear_sent"}}""");
        await Reply(ok);
        await Reply(ok);
        await first.WaitAsync(TimeSpan.FromSeconds(5), Ct);

        var second = _client.ClearAsync("s1", Ct);
        var id = Id(await Request());
        Assert.False(second.IsCompleted);
        await Reply(Answer(id, """{"ok":true,"result":{"sessionId":"s1","status":"clear_sent"}}"""));
        await second.WaitAsync(TimeSpan.FromSeconds(5), Ct);
        Assert.Equal(0, _exited);
    }

    [Theory]
    [InlineData("\"set\"", LocationStatus.Set)]
    [InlineData("\"unknown\"", LocationStatus.Unknown)]
    [InlineData("\"idle\"", LocationStatus.Idle)]
    [InlineData("null", null)]
    public async Task Error_CarriesCodeAndLocation(string location, LocationStatus? expected)
    {
        var set = _client.SetAsync("s1", At(1, 2), Ct);
        await Reply(Answer(
            Id(await Request()),
            """{"ok":false,"error":{"code":"DEVICE_REJECTED","message":"拒否","retryable":true,"location":""" + location + "}}"));
        var error = await Assert.ThrowsAsync<DeviceHostException>(() => set);
        Assert.Equal(("DEVICE_REJECTED", "拒否", expected), (error.Code, error.Message, error.Location));
    }

    [Fact]
    public async Task UnexpectedSuccessShape_IsNotSuccess()
    {
        var set = _client.SetAsync("s1", At(1, 2), Ct);
        await Reply(Answer(Id(await Request()), """{"ok":true,"result":{"sessionId":"s1","status":"other"}}"""));
        var error = await Assert.ThrowsAsync<DeviceHostException>(() => set);
        Assert.Equal(LocationStatus.Unknown, error.Location);
    }

    [Fact]
    public async Task Coordinates_AreInvariant()
    {
        var culture = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("de-DE");
        try
        {
            _ = _client.SetAsync("s1", At(35.681236, 139.767125), Ct);
            var parameters = (await Request()).GetProperty("params");
            Assert.Equal("35.681236", parameters.GetProperty("latitude").GetRawText());
            Assert.Equal("139.767125", parameters.GetProperty("longitude").GetRawText());
        }
        finally
        {
            CultureInfo.CurrentCulture = culture;
        }
    }

    [Fact]
    public async Task Events_AreRaised()
    {
        var lists = new List<DeviceList>();
        var lost = new TaskCompletionSource<(string, LocationStatus)>();
        _client.DevicesChanged += lists.Add;
        _client.Disconnected += (id, location) => lost.TrySetResult((id, location));
        await Reply("""{"event":"device.listChanged","devices":[{"deviceId":"d1","fingerprint":"f","name":"n","model":null,"iosVersion":null}]}""");
        await Reply("""{"event":"device.listChanged","devices":[],"error":{"code":"USB_SERVICE_UNAVAILABLE","message":"サービス","retryable":true}}""");
        await Reply("""{"event":"device.disconnected","sessionId":"s1","location":"unknown"}""");
        Assert.Equal(("s1", LocationStatus.Unknown), await lost.Task.WaitAsync(TimeSpan.FromSeconds(5), Ct));
        Assert.Equal("n", Assert.Single(lists[0].Devices).Name);
        Assert.Null(lists[0].Problem);
        Assert.Equal("サービス", lists[1].Problem);
    }

    [Fact]
    public async Task Eof_FailsPendingAndLaterRequests()
    {
        var set = _client.SetAsync("s1", At(1, 2), Ct);
        await Request();
        await _fromHost.Writer.CompleteAsync();
        var error = await Assert.ThrowsAsync<DeviceHostException>(() => set);
        Assert.Equal(("HOST_EXITED", LocationStatus.Unknown), (error.Code, error.Location));
        var later = await Assert.ThrowsAsync<DeviceHostException>(() => _client.OpenAsync("d1", false, Ct));
        Assert.Equal(("HOST_EXITED", null), (later.Code, later.Location));
        Assert.Equal(1, _exited);
    }

    [Fact]
    public async Task NoResponse_EndsTheConnection()
    {
        var set = _client.SetAsync("s1", At(1, 2), Ct);
        await Request();
        _time.Advance(TimeSpan.FromSeconds(14));
        Assert.False(set.IsCompleted);
        _time.Advance(TimeSpan.FromSeconds(2));
        var error = await Assert.ThrowsAsync<DeviceHostException>(() => set);
        Assert.Equal(("HOST_EXITED", LocationStatus.Unknown), (error.Code, error.Location));
        Assert.Equal(1, _exited);
    }

    private static GeoCoordinate At(double latitude, double longitude)
    {
        Assert.True(GeoCoordinate.TryCreate(latitude, longitude, out var c));
        return c;
    }

    /// <summary>応答の本文に id を足す。</summary>
    private static string Answer(int id, string body) => $"{{\"id\":{id},{body[1..]}";

    private static int Id(JsonElement request) => request.GetProperty("id").GetInt32();

    private async Task<JsonElement> Request()
    {
        var line = await _requests.ReadLineAsync(Ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), Ct);
        return JsonDocument.Parse(line!).RootElement.Clone();
    }

    private async Task Reply(string line)
    {
        // 読み手が追いつかないと書き込みが止まるため、大きな行もそのまま流す。
        await _fromHost.Writer.WriteAsync(Encoding.UTF8.GetBytes(line + "\n"), Ct);
    }
}
