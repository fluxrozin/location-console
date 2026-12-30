using System.Buffers;
using System.Collections.Concurrent;
using System.IO.Pipelines;
using System.Text.Json;

namespace LocationConsole.Core.Devices;

/// <summary>DeviceHost との JSON Lines のやり取り。形式は docs/ipc.md。</summary>
/// <remarks>
/// 応答が期限までに来なければ、遅れて実行された結果と食い違わないよう、通信全体を失敗として終える。
/// </remarks>
public sealed class DeviceHostClient(Stream toHost, Stream fromHost, TimeProvider time) : IAsyncDisposable
{
    private const int Protocol = 1;
    private const int MaxLineBytes = 1024 * 1024;

    // DeviceHost 側の上限に、後片付けと通信の余裕を加えた時間。
    private static readonly TimeSpan Margin = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan HelloLimit = TimeSpan.FromSeconds(30); // 初回は読み込みに時間がかかる
    private static readonly TimeSpan OpenLimit = TimeSpan.FromSeconds(30) + Margin;
    private static readonly TimeSpan PairLimit = TimeSpan.FromSeconds(90) + Margin;
    private static readonly TimeSpan SetLimit = TimeSpan.FromSeconds(10) + Margin;
    private static readonly TimeSpan ClearLimit = TimeSpan.FromSeconds(5) + Margin;
    private static readonly TimeSpan ShutdownLimit = TimeSpan.FromSeconds(10) + Margin;

    private readonly ConcurrentDictionary<int, TaskCompletionSource<JsonElement>> _pending = new();
    private readonly SemaphoreSlim _writing = new(1, 1);
    private readonly CancellationTokenSource _stopped = new();
    private int _lastId;
    private int _failed;

    public event Action<DeviceList>? DevicesChanged;

    public event Action<string, LocationStatus>? Disconnected;

    /// <summary>通信が終わったとき、一度だけ呼ばれる。</summary>
    public event Action? Exited;

    /// <summary>読み取りを始める。イベントの登録を済ませてから呼ぶ。</summary>
    public void Start() => _ = Task.Run(ReadAsync);

    public Task HelloAsync(string salt, CancellationToken ct) =>
        SendAsync("hello", new() { ["protocol"] = Protocol, ["salt"] = salt }, HelloLimit, null, _ => true, ct);

    public Task<DeviceConnection> OpenAsync(string deviceId, bool pair, CancellationToken ct) => SendAsync(
        "device.open",
        new() { ["deviceId"] = deviceId, ["pair"] = pair },
        pair ? PairLimit : OpenLimit,
        null,
        r => new DeviceConnection(Required(r, "sessionId"), ReadDevice(r.GetProperty("device"))),
        ct);

    public Task SetAsync(string sessionId, GeoCoordinate coordinate, CancellationToken ct) => SendAsync(
        "location.set",
        new() { ["sessionId"] = sessionId, ["latitude"] = coordinate.Latitude, ["longitude"] = coordinate.Longitude },
        SetLimit,
        LocationStatus.Unknown,
        r => RequireStatus(r, "set_acknowledged"),
        ct);

    public Task ClearAsync(string sessionId, CancellationToken ct) => SendAsync(
        "location.clear",
        new() { ["sessionId"] = sessionId },
        ClearLimit,
        LocationStatus.Unknown,
        r => RequireStatus(r, "clear_sent"),
        ct);

    public Task<LocationStatus> ShutdownAsync(CancellationToken ct) => SendAsync(
        "shutdown", [], ShutdownLimit, LocationStatus.Unknown, r => ReadStatus(r) ?? LocationStatus.Unknown, ct);

    public async ValueTask DisposeAsync()
    {
        Fail(notify: false);
        await toHost.DisposeAsync().ConfigureAwait(false);
        await fromHost.DisposeAsync().ConfigureAwait(false);
    }

    /// <param name="onLost">応答を失ったときに考えられる、位置の状態。</param>
    private async Task<T> SendAsync<T>(
        string method, Dictionary<string, object> parameters, TimeSpan limit, LocationStatus? onLost,
        Func<JsonElement, T> read, CancellationToken ct)
    {
        var id = Interlocked.Increment(ref _lastId);
        var completion = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = completion;
        try
        {
            if (Volatile.Read(ref _failed) != 0)
                throw new IOException();
            var exchange = ExchangeAsync(
                JsonSerializer.SerializeToUtf8Bytes(new { id, method, @params = parameters }), completion.Task);
            var response = await exchange.WaitAsync(limit, time, ct).ConfigureAwait(false);
            if (response.GetProperty("ok").GetBoolean())
                return read(response.GetProperty("result"));

            var error = response.GetProperty("error");
            throw new DeviceHostException(Required(error, "code"), Required(error, "message"), ReadStatus(error));
        }
        catch (Exception e) when (e is TimeoutException or IOException or ObjectDisposedException)
        {
            Fail(notify: true);
            throw new DeviceHostException(
                DeviceHostException.HostExited, "iPhone との通信プログラムが応答しなくなりました。", onLost, e);
        }
        catch (Exception e) when (IsUnexpectedShape(e))
        {
            throw new DeviceHostException("INTERNAL", "通信プログラムの応答を読めませんでした。", onLost, e);
        }
        finally
        {
            _pending.TryRemove(id, out _);
        }
    }

    private async Task<JsonElement> ExchangeAsync(byte[] request, Task<JsonElement> response)
    {
        await _writing.WaitAsync(_stopped.Token).ConfigureAwait(false);
        try
        {
            await toHost.WriteAsync((byte[])[.. request, (byte)'\n'], _stopped.Token).ConfigureAwait(false);
            await toHost.FlushAsync(_stopped.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException e)
        {
            throw new IOException(null, e);
        }
        finally
        {
            _writing.Release();
        }

        return await response.ConfigureAwait(false);
    }

    private async Task ReadAsync()
    {
        var reader = PipeReader.Create(fromHost, new StreamPipeReaderOptions(leaveOpen: true));
        var skipping = false;
        try
        {
            while (true)
            {
                var read = await reader.ReadAsync(_stopped.Token).ConfigureAwait(false);
                var buffer = read.Buffer;
                while (buffer.PositionOf((byte)'\n') is { } end)
                {
                    if (!skipping)
                        Handle(buffer.Slice(0, end));
                    skipping = false;
                    buffer = buffer.Slice(buffer.GetPosition(1, end));
                }

                if (read.IsCompleted)
                    break;
                if (buffer.Length > MaxLineBytes)
                {
                    skipping = true; // 長すぎる行は、次の改行まで捨てる
                    buffer = buffer.Slice(buffer.End);
                }

                reader.AdvanceTo(buffer.Start, buffer.End);
            }
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException or OperationCanceledException or InvalidOperationException)
        {
            // 相手の終了と同じに扱う。
        }

        Fail(notify: true);
    }

    private void Handle(ReadOnlySequence<byte> line)
    {
        try
        {
            using var json = JsonDocument.Parse(line);
            var message = json.RootElement;
            if (message.TryGetProperty("event", out var name))
                Raise(name.GetString(), message);
            else if (message.GetProperty("id").TryGetInt32(out var id) && _pending.TryGetValue(id, out var waiting))
                waiting.TrySetResult(message.Clone());
        }
        catch (Exception e) when (IsUnexpectedShape(e))
        {
            // 読めない行は無視する。応答だった場合は、その要求が期限で失敗する。
        }
    }

    private void Raise(string? name, JsonElement message)
    {
        switch (name)
        {
            case "device.listChanged":
                var devices = message.GetProperty("devices").EnumerateArray().Select(ReadDevice).ToList();
                var problem = message.TryGetProperty("error", out var error) ? Required(error, "message") : null;
                DevicesChanged?.Invoke(new DeviceList(devices, problem));
                break;
            case "device.disconnected":
                Disconnected?.Invoke(Required(message, "sessionId"), ReadStatus(message) ?? LocationStatus.Unknown);
                break;
        }
    }

    private void Fail(bool notify)
    {
        if (Interlocked.Exchange(ref _failed, 1) != 0)
            return;
        _stopped.Cancel();
        // 要求の失敗を受け取った側が、終了をすでに知っているようにする。
        if (notify)
            Exited?.Invoke();
        foreach (var waiting in _pending.Values)
            waiting.TrySetException(new IOException());
    }

    private static DeviceInfo ReadDevice(JsonElement d) => new(
        Required(d, "deviceId"), Required(d, "fingerprint"), Optional(d, "name"), Optional(d, "model"), Optional(d, "iosVersion"));

    private static string Required(JsonElement e, string name) => Optional(e, name) ?? throw new KeyNotFoundException(name);

    private static string? Optional(JsonElement e, string name) => e.GetProperty(name).GetString();

    private static bool RequireStatus(JsonElement result, string expected) =>
        Required(result, "status") == expected ? true : throw new KeyNotFoundException("status");

    private static LocationStatus? ReadStatus(JsonElement e) => Optional(e, "location") switch
    {
        null => null,
        "idle" => LocationStatus.Idle,
        "set" => LocationStatus.Set,
        "clear_sent" => LocationStatus.ClearSent,
        _ => LocationStatus.Unknown,
    };

    private static bool IsUnexpectedShape(Exception e) =>
        e is JsonException or KeyNotFoundException or InvalidOperationException or FormatException;
}
