using LocationConsole.Core;
using LocationConsole.Core.Devices;

namespace LocationConsole.Tests.Devices;

/// <summary>呼び出しを記録し、応答の保留と失敗を指定できる DeviceHost。</summary>
internal sealed class FakeDeviceHost : IDeviceHost
{
    private int _sessions;

    public static readonly DeviceInfo X = new("d1", "fp-x", "X", "iPhone", "18.6");
    public static readonly DeviceInfo Y = new("d2", "fp-y", "Y", "iPhone", "18.6");

    public event Action<DeviceList>? DevicesChanged;

    public event Action<string, LocationStatus>? Disconnected;

    public event Action? Exited;

    public List<string> Calls { get; } = [];

    public List<GeoCoordinate> Sent { get; } = [];

    public DeviceInfo[] Present { get; set; } = [X];

    public Func<bool, Task> OnOpen { get; set; } = _ => Task.CompletedTask;

    public Func<Task> OnSet { get; set; } = () => Task.CompletedTask;

    public Func<Task> OnClear { get; set; } = () => Task.CompletedTask;

    public Func<Task> OnStart { get; set; } = () => Task.CompletedTask;

    public string Session => $"s{_sessions}";

    public int Count(string call) => Calls.Count(c => c == call);

    public void Announce(params DeviceInfo[] devices)
    {
        Present = devices;
        DevicesChanged?.Invoke(new DeviceList(devices, null));
    }

    public void Fail(string problem) => DevicesChanged?.Invoke(new DeviceList([], problem));

    /// <summary>ケーブルを抜いたときと同じ順に知らせる。</summary>
    public void Unplug(LocationStatus location)
    {
        var stale = Present;
        Present = [];
        Disconnected?.Invoke(Session, location);
        DevicesChanged?.Invoke(new DeviceList(stale, null)); // 一覧からは少し遅れて消える
        Announce();
    }

    public void RaiseDisconnected(string session) => Disconnected?.Invoke(session, LocationStatus.Idle);

    public void Exit() => Exited?.Invoke();

    public async Task StartAsync(string salt, CancellationToken ct)
    {
        Calls.Add("start");
        await OnStart();
        Announce(Present);
    }

    public async Task<DeviceConnection> OpenAsync(string deviceId, bool pair, CancellationToken ct)
    {
        Calls.Add(pair ? "pair" : "open");
        if (Present.FirstOrDefault(d => d.DeviceId == deviceId) is not { } device)
            throw new DeviceHostException("DEVICE_DISCONNECTED", "見つかりません。");
        await OnOpen(pair);
        _sessions++;
        return new DeviceConnection(Session, device);
    }

    public Task SetAsync(string sessionId, GeoCoordinate coordinate, CancellationToken ct)
    {
        Assert.Equal(Session, sessionId);
        Calls.Add("set");
        Sent.Add(coordinate);
        return OnSet();
    }

    public Task ClearAsync(string sessionId, CancellationToken ct)
    {
        Assert.Equal(Session, sessionId);
        Calls.Add("clear");
        return OnClear();
    }

    public Task<LocationStatus> ShutdownAsync(CancellationToken ct)
    {
        Calls.Add("shutdown");
        return Task.FromResult(LocationStatus.Idle);
    }

    public ValueTask DisposeAsync()
    {
        Calls.Add("dispose");
        return ValueTask.CompletedTask;
    }
}
