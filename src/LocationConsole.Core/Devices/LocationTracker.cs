namespace LocationConsole.Core.Devices;

/// <summary>1 台の iPhone について、設定と解除の結果を記録する。確認できていないことを成功にしない。</summary>
public sealed class LocationTracker
{
    private GeoCoordinate? _sending;
    private bool _lostWhileBusy;

    public LocationStatus Status { get; private set; }

    public bool IsBusy { get; private set; }

    /// <summary>最後に設定が成功した位置。端末が測った現在地ではない。</summary>
    public GeoCoordinate? LastSet { get; private set; }

    /// <summary>LastSet が今も有効か分からないとき true。</summary>
    public bool LastSetIsPast => LastSet is not null && Status == LocationStatus.Unknown;

    /// <summary>別の端末に切り替えたとき、状態を始めからにする。</summary>
    public void Reset(LocationStatus status)
    {
        (Status, LastSet, _sending, IsBusy, _lostWhileBusy) = (status, null, null, false, false);
    }

    public void BeginSet(GeoCoordinate coordinate)
    {
        Begin();
        _sending = coordinate;
    }

    public void BeginClear() => Begin();

    public void SetSucceeded()
    {
        End();
        LastSet = _sending;
        Status = _lostWhileBusy ? LocationStatus.Unknown : LocationStatus.Set;
    }

    public void ClearSent()
    {
        End();
        Apply(_lostWhileBusy ? LocationStatus.Unknown : LocationStatus.ClearSent);
    }

    /// <param name="location">DeviceHost が知らせた失敗後の状態。要求が端末に届いていなければ null。</param>
    public void Failed(LocationStatus? location)
    {
        End();
        Update(location);
    }

    /// <summary>接続を失った。実行中の操作は、その結果が別に届く。</summary>
    public void Lost(LocationStatus location)
    {
        _lostWhileBusy = IsBusy;
        Update(location);
    }

    private void Begin()
    {
        if (IsBusy)
            throw new InvalidOperationException("前の操作が終わっていません。");
        (IsBusy, _lostWhileBusy, _sending) = (true, false, null);
    }

    private void End()
    {
        if (!IsBusy)
            throw new InvalidOperationException("実行中の操作がありません。");
        IsBusy = false;
    }

    private void Update(LocationStatus? location)
    {
        // 起動し直した DeviceHost は以前の設定を知らない。不明な状態は、解除を送るまで残す。
        if (location is not { } known || (Status == LocationStatus.Unknown && known == LocationStatus.Idle))
            return;
        Apply(known);
    }

    private void Apply(LocationStatus status)
    {
        Status = status;
        if (status is LocationStatus.Idle or LocationStatus.ClearSent)
            LastSet = null;
    }
}
