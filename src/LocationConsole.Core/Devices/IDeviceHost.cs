namespace LocationConsole.Core.Devices;

/// <summary>iPhone に設定した位置について、分かっていること。</summary>
public enum LocationStatus
{
    /// <summary>この接続では何も設定していない。</summary>
    Idle,

    /// <summary>設定要求が成功した。</summary>
    Set,

    /// <summary>解除要求を送った。端末は応答を返さないので、解除できたとは限らない。</summary>
    ClearSent,

    /// <summary>位置が残っている可能性がある。</summary>
    Unknown,
}

/// <param name="DeviceId">DeviceHost の起動中だけ有効な番号。</param>
/// <param name="Fingerprint">端末の同一性を確かめる値。UDID のソルト付きハッシュ。</param>
public sealed record DeviceInfo(string DeviceId, string Fingerprint, string? Name, string? Model, string? IosVersion);

/// <param name="Problem">一覧を取得できない理由。取得できていれば null。</param>
public sealed record DeviceList(IReadOnlyList<DeviceInfo> Devices, string? Problem);

public sealed record DeviceConnection(string SessionId, DeviceInfo Device);

/// <param name="location">失敗後の状態。その接続について分からなければ null。</param>
public sealed class DeviceHostException(string code, string message, LocationStatus? location = null, Exception? inner = null)
    : Exception(message, inner)
{
    public const string HostExited = "HOST_EXITED";
    public const string HostMissing = "HOST_MISSING";

    public string Code => code;

    public LocationStatus? Location => location;
}

/// <summary>iPhone との通信を受け持つ別プロセス。イベントは UI スレッド以外から呼ばれる。</summary>
/// <remarks>操作の失敗はすべて <see cref="DeviceHostException"/> で知らせる。自動の再送はしない。</remarks>
public interface IDeviceHost : IAsyncDisposable
{
    event Action<DeviceList>? DevicesChanged;

    /// <summary>接続を失ったとき。引数は sessionId と、失った後の状態。</summary>
    event Action<string, LocationStatus>? Disconnected;

    /// <summary>予期せず終了したか、応答しないため終了させたとき。一度だけ呼ばれる。</summary>
    event Action? Exited;

    Task StartAsync(string salt, CancellationToken ct);

    /// <param name="pair">true のときだけ、iPhone に「信頼」の確認を出す。</param>
    Task<DeviceConnection> OpenAsync(string deviceId, bool pair, CancellationToken ct);

    Task SetAsync(string sessionId, GeoCoordinate coordinate, CancellationToken ct);

    Task ClearAsync(string sessionId, CancellationToken ct);

    /// <summary>必要なら解除を試みて終了する。終了時の状態を返す。</summary>
    Task<LocationStatus> ShutdownAsync(CancellationToken ct);
}
