using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LocationConsole.Core;
using LocationConsole.Core.Devices;

namespace LocationConsole;

/// <param name="IsPast">今も有効か分からない、過去の記録。</param>
public sealed record ActivePin(GeoCoordinate Coordinate, bool IsPast);

public enum ExitState
{
    None,
    Working,
    Failed,
}

/// <summary>
/// 画面の状態。座標を送るのは <see cref="SetCommand"/> だけで、再接続や再起動では送信も解除もしない。
/// </summary>
/// <remarks>すべて UI スレッドで動かす。DeviceHost のイベントは dispatch で移す。</remarks>
public sealed class MainViewModel : ObservableObject
{
    private static readonly TimeSpan ReconnectAfterSet = TimeSpan.FromSeconds(3);

    private readonly Func<IDeviceHost> _hostFactory;
    private readonly RecoveryStore _recovery;
    private readonly Action<Action> _dispatch;
    private readonly LocationTracker _tracker = new();
    private readonly HashSet<string> _triedAutomatically = []; // 自動接続を試した端末。挿し直すまで繰り返さない
    private readonly HashSet<string> _lostSessions = [];

    private IDeviceHost? _host;
    private string? _hostProblem;
    private string? _listProblem;
    private string? _connectProblem;
    private bool _starting;
    private bool _connecting;
    private DeviceInfo? _selectedDevice;
    private DeviceConnection? _connection;
    private string? _trackedFingerprint; // _tracker が表している端末
    private bool _updatingDevices;

    private Task _setting = Task.CompletedTask;
    private Task _clear = Task.CompletedTask;
    private bool _clearing;
    private bool _unreadableRecord;

    private string _latitudeText = "";
    private string _longitudeText = "";
    private bool _isEditing;

    private string _exitProgress = "";
    private bool _exitWrongDevice;

    public MainViewModel(Func<IDeviceHost> hostFactory, RecoveryStore recovery, Action<Action> dispatch)
    {
        (_hostFactory, _recovery, _dispatch) = (hostFactory, recovery, dispatch);
        _unreadableRecord = recovery.WasUnreadable;
        ConnectCommand = new AsyncRelayCommand(() => ConnectAsync(SelectedDevice, pair: false), () => CanConnect);
        RequestTrustCommand = new AsyncRelayCommand(() => ConnectAsync(SelectedDevice, pair: true), () => CanRequestTrust);
        RestartHostCommand = new AsyncRelayCommand(StartAsync, () => CanRestartHost);
        SetCommand = new AsyncRelayCommand(SetAsync, () => SetDisabledReason.Length == 0);
        ClearCommand = new AsyncRelayCommand(ClearAsync, () => IsConnected && !_clearing && !_connecting);
        RetryExitCommand = new AsyncRelayCommand(ExitAsync);
        ForceExitCommand = new AsyncRelayCommand(ForceExitAsync);
        CancelExitCommand = new RelayCommand(CancelExit);
        AcknowledgeRecordCommand = new RelayCommand(AcknowledgeRecord);
    }

    /// <summary>終了の準備ができた。</summary>
    public event Action? CloseRequested;

    /// <summary>入力した地点を地図の中央に出してほしい。</summary>
    public event Action<GeoCoordinate>? CenterRequested;

    public AsyncRelayCommand ConnectCommand { get; }

    public AsyncRelayCommand RequestTrustCommand { get; }

    public AsyncRelayCommand RestartHostCommand { get; }

    public AsyncRelayCommand SetCommand { get; }

    public AsyncRelayCommand ClearCommand { get; }

    public AsyncRelayCommand RetryExitCommand { get; }

    public AsyncRelayCommand ForceExitCommand { get; }

    public RelayCommand CancelExitCommand { get; }

    public RelayCommand AcknowledgeRecordCommand { get; }

    /// <summary>設定の結果が出た後、終了のための解除全体にかけてよい時間。</summary>
    public TimeSpan ExitLimit { get; init; } = TimeSpan.FromSeconds(10);

    // --- 端末 ---

    public IReadOnlyList<DeviceInfo> Devices { get; private set; } = [];

    public DeviceInfo? SelectedDevice
    {
        get => _selectedDevice;
        set
        {
            // 一覧を差し替えると、ComboBox が選択を null に戻そうとする。
            if (_updatingDevices || value == _selectedDevice)
                return;
            _selectedDevice = value;
            _connectProblem = null;
            CanRequestTrust = false;
            Refresh();
        }
    }

    public DeviceInfo? ConnectedDevice => _connection?.Device;

    public bool IsConnected => _connection is not null;

    public bool HasSeveralDevices => Devices.Count > 1;

    /// <summary>位置が残っている端末から離れると解除できなくなるので、先に解除してもらう。</summary>
    public bool CanChangeDevice => !_connecting && !IsWorking && !(IsConnected && MayRemain);

    public bool CanConnect => _host is not null && CanChangeDevice && SelectedDevice is { } device
        && device.DeviceId != ConnectedDevice?.DeviceId;

    public bool CanRequestTrust { get; private set; }

    public bool CanRestartHost => _hostProblem is not null && !_starting;

    /// <summary>接続状況。ランプの横に短く出す。</summary>
    public string ConnectionText => _hostProblem is not null ? "未接続"
        : _starting ? "準備しています…"
        : _connecting ? "接続しています…"
        : IsConnected ? "接続中" : "未接続";

    /// <summary>接続していない理由と、つなぐための操作。接続中と処理中は空。</summary>
    public string DeviceStatusText
    {
        get
        {
            if (_hostProblem is not null)
                return _hostProblem;
            if (_starting || _connecting || IsConnected)
                return "";
            if (_connectProblem is not null)
                return _connectProblem;
            if (_listProblem is not null)
                return _listProblem;
            return Devices.Count switch
            {
                0 => "iPhone を USB で接続し、ロックを解除してください",
                1 => "前と違う iPhone です。使うには「接続」を押してください",
                _ => "iPhone が複数あります。使う 1 台を選んで「接続」を押してください",
            };
        }
    }

    /// <summary>緑のランプを出すか。接続の切り替え中は、前の接続が残っていても出さない。</summary>
    public bool ShowsConnectedLamp => IsConnected && !_connecting && !_starting && _hostProblem is null;

    /// <summary>接続中の端末の詳細。ポインターを重ねたときだけ見せる。</summary>
    public string? DeviceDetail => ShowsConnectedLamp && ConnectedDevice is { } device
        ? $"{device.Name ?? "名称不明"}（{device.Model ?? "機種不明"}・iOS {device.IosVersion ?? "不明"}）"
        : null;

    /// <summary>ステータスバーの 1 行に出す文。いちばん必要なものを 1 つだけ選ぶ。</summary>
    public string StatusMessage
    {
        get
        {
            if (!ShowsConnectedLamp)
                return DeviceStatusText;
            if (IsWorking)
                return ResultText;
            // 地点を選ぶ案内は、結果より優先しない。解除の後に「現在地を確認」を隠さないため。
            var choosing = SelectedDevice?.DeviceId == ConnectedDevice?.DeviceId
                && InputError.Length == 0 && !_isEditing && Candidate is null;
            return SetDisabledReason.Length > 0 && !(choosing && ResultText.Length > 0) ? SetDisabledReason : ResultText;
        }
    }

    // --- 位置 ---

    public LocationStatus Status => _tracker.Status;

    public ActivePin? ActivePin => _tracker.LastSet is { } c ? new ActivePin(c, _tracker.LastSetIsPast) : null;

    public string ResultText { get; private set; } = "";

    /// <summary>送信できない理由。送信できるなら空。</summary>
    public string SetDisabledReason
    {
        get
        {
            if (_hostProblem is not null)
                return "iPhone との通信プログラムが動いていません";
            if (_connecting)
                return "iPhone に接続しています";
            if (!IsConnected)
                return "iPhone に接続していません";
            // 選択欄に見えている端末と違う端末へ送らない。
            if (SelectedDevice is { } selected && selected.DeviceId != ConnectedDevice?.DeviceId)
                return "選んだ iPhone に「接続」してから設定してください";
            if (IsWorking || ExitState != ExitState.None)
                return "処理しています";
            if (InputError.Length > 0)
                return InputError;
            if (_isEditing)
                return "座標の入力を Enter で確定してください";
            if (Candidate is not { } candidate)
                return "地図をクリックするか、検索して地点を選んでください";
            return candidate.IsDisplayable ? "" : "地図に表示できない緯度のため、設定できません";
        }
    }

    /// <summary>設定中に常に出す注意。</summary>
    public string Reminder => IsConnected && Status == LocationStatus.Set ? "ケーブルを抜く前に、位置情報を解除してください。" : "";

    public bool EmphasizeClear => IsConnected && Status == LocationStatus.Unknown;

    public bool HasUnreadableRecord => _unreadableRecord;

    /// <summary>位置が残っている可能性の警告。解除要求を送れるまで消えない。</summary>
    public string WarningText
    {
        get
        {
            var warnings = new List<string>();
            if (Status == LocationStatus.Unknown)
            {
                warnings.Add(IsConnected
                    ? "この iPhone に、設定した位置が残っている可能性があります。「位置情報を解除」を押してください。"
                    : _hostProblem is not null
                        ? "iPhone に、設定した位置が残っている可能性があります。「再起動」を押し、接続したら「位置情報を解除」を押してください。"
                        : "iPhone に、設定した位置が残っている可能性があります。つなぎ直して「位置情報を解除」を押してください。");
            }

            if (_recovery.Unresolved.Any(f => f != _trackedFingerprint))
            {
                warnings.Add(_trackedFingerprint is null
                    ? "前回設定した位置が、iPhone に残っている可能性があります。つないで解除してください。"
                    : "別の iPhone にも、設定した位置が残っている可能性があります。その iPhone をつないで解除してください。");
            }

            if (_unreadableRecord)
                warnings.Add("前回の記録を読めませんでした。iPhone の地図で現在地を確認し、違っていれば解除してください。確かめたら「確認しました」を押してください。");
            return string.Join('\n', warnings);
        }
    }

    private bool IsWorking => _tracker.IsBusy || _clearing;

    private bool MayRemain => Status is LocationStatus.Set or LocationStatus.Unknown;

    // --- 候補の座標 ---

    public GeoCoordinate? Candidate { get; private set; }

    public string InputError { get; private set; } = "";

    public string LatitudeText
    {
        get => _latitudeText;
        set => Edit(ref _latitudeText, value);
    }

    public string LongitudeText
    {
        get => _longitudeText;
        set => Edit(ref _longitudeText, value);
    }

    public void PickOnMap(GeoCoordinate coordinate) => SetCandidate(coordinate);

    /// <summary>入力欄の値を候補にする。端末へは送らない。</summary>
    public void CommitCoordinates()
    {
        if (!_isEditing)
            return;
        if (string.IsNullOrWhiteSpace(LatitudeText) && string.IsNullOrWhiteSpace(LongitudeText))
        {
            SetCandidate(null);
            return;
        }

        // 触っていない欄は、表示用に丸めた値ではなく元の値を使う。
        double latitude, longitude;
        if (Candidate is { } old && LatitudeText == CoordinateText.Format(old.Latitude))
            latitude = old.Latitude;
        else if (!CoordinateText.TryParseLatitude(LatitudeText, out latitude))
            InputError = "緯度は -90 から 90 までの数値で入力してください";
        if (Candidate is { } known && LongitudeText == CoordinateText.Format(known.Longitude))
            longitude = known.Longitude;
        else if (!CoordinateText.TryParseLongitude(LongitudeText, out longitude) && InputError.Length == 0)
            InputError = "経度は -180 から 180 までの数値で入力してください";

        if (InputError.Length == 0 && GeoCoordinate.TryCreate(latitude, longitude, out var coordinate))
        {
            SetCandidate(coordinate);
            CenterRequested?.Invoke(coordinate);
        }

        Refresh();
    }

    /// <summary>「緯度, 経度」の貼り付けを受け取る。違う形なら false を返し、通常の貼り付けに任せる。</summary>
    public bool PastePair(string text)
    {
        if (!CoordinateText.TryParsePair(text, out var coordinate))
            return false;
        SetCandidate(coordinate);
        CenterRequested?.Invoke(coordinate);
        return true;
    }

    /// <summary>編集を戻す。編集していなければ候補を消す。端末の位置は解除しない。</summary>
    public void CancelEdit() => SetCandidate(_isEditing ? Candidate : null);

    private void Edit(ref string field, string value)
    {
        if (field == value)
            return;
        field = value;
        (_isEditing, InputError) = (true, "");
        Refresh();
    }

    private void SetCandidate(GeoCoordinate? coordinate)
    {
        Candidate = coordinate;
        _latitudeText = coordinate is { } a ? CoordinateText.Format(a.Latitude) : "";
        _longitudeText = coordinate is { } o ? CoordinateText.Format(o.Longitude) : "";
        (_isEditing, InputError) = (false, "");
        Refresh();
    }

    // --- 通信プログラムと接続 ---

    /// <summary>通信プログラムを起動する。止まったときの再起動も同じ。自動では起動し直さない。</summary>
    public async Task StartAsync()
    {
        if (_starting)
            return;
        var old = _host;
        var host = _hostFactory();
        (_host, _starting, _hostProblem, _listProblem, _connectProblem) = (host, true, null, null, null);
        _triedAutomatically.Clear();
        _lostSessions.Clear();
        host.DevicesChanged += list => Dispatch(host, () => OnDevicesChanged(list));
        host.Disconnected += (session, location) => Dispatch(host, () => OnDisconnected(session, location));
        host.Exited += () => Dispatch(host, () => OnHostExited("iPhone との通信プログラムが止まりました。"));
        Refresh();
        try
        {
            if (old is not null)
                await old.DisposeAsync();
            await host.StartAsync(_recovery.Salt, CancellationToken.None);
        }
        catch (DeviceHostException e)
        {
            if (_host == host)
                OnHostExited(e.Message);
        }
        finally
        {
            _starting = false;
            Refresh();
        }
    }

    private void Dispatch(IDeviceHost host, Action action) => _dispatch(() =>
    {
        // 起動し直した後に届いた、古い通信プログラムからの知らせは捨てる。
        if (_host == host)
            action();
    });

    private void OnDevicesChanged(DeviceList list)
    {
        _updatingDevices = true;
        try
        {
            Devices = list.Devices;
            _listProblem = list.Problem;
            _triedAutomatically.IntersectWith(list.Devices.Select(d => d.DeviceId));
            var wanted = ConnectedDevice?.DeviceId ?? _selectedDevice?.DeviceId;
            _selectedDevice = list.Devices.FirstOrDefault(d => d.DeviceId == wanted)
                ?? (list.Devices.Count == 1 ? list.Devices[0] : null);
            if (_selectedDevice is null)
                (_connectProblem, CanRequestTrust) = (null, false);
            Refresh();
        }
        finally
        {
            _updatingDevices = false;
        }

        Refresh();
        ConnectAutomatically();
    }

    /// <summary>1 台だけで、前と同じ端末か初めての端末なら接続する。座標は送らない。</summary>
    private void ConnectAutomatically()
    {
        if (IsConnected || _connecting || Devices.Count != 1)
            return;
        var device = Devices[0];
        if (_trackedFingerprint is not null && device.Fingerprint != _trackedFingerprint)
            return;
        if (_triedAutomatically.Add(device.DeviceId))
            _ = ConnectAsync(device, pair: false);
    }

    private async Task ConnectAsync(DeviceInfo? device, bool pair)
    {
        if (_host is not { } host || device is null || _connecting)
            return;
        (_connecting, _connectProblem, CanRequestTrust) = (true, null, false);
        Refresh();
        try
        {
            var connection = await host.OpenAsync(device.DeviceId, pair, CancellationToken.None);
            if (_host != host || _hostProblem is not null)
                return;
            Track(connection.Device.Fingerprint);
            if (_lostSessions.Contains(connection.SessionId))
                _connectProblem = "iPhone との接続が切れました。USB 接続を確認してください。";
            else
                _connection = connection;
        }
        catch (DeviceHostException e)
        {
            // 別の端末への切り替えに失敗したときも、前の接続は DeviceHost が閉じている。
            _connection = null;
            _connectProblem = e.Message;
            CanRequestTrust = e.Code == "NOT_TRUSTED";
        }
        finally
        {
            _connecting = false;
            Refresh();
        }

        // 接続中に抜き差しされていたら、一覧の知らせを取りこぼしている。
        ConnectAutomatically();
    }

    private void Track(string fingerprint)
    {
        if (_trackedFingerprint == fingerprint)
            return;
        _trackedFingerprint = fingerprint;
        _tracker.Reset(_recovery.Unresolved.Contains(fingerprint) ? LocationStatus.Unknown : LocationStatus.Idle);
    }

    private void OnDisconnected(string session, LocationStatus location)
    {
        _lostSessions.Add(session);
        if (_connection?.SessionId != session)
            return;
        _triedAutomatically.Remove(_connection.Device.DeviceId);
        _connection = null;
        _tracker.Lost(location);
        ResultText = ""; // 接続中の結果は、もう今の状態を表していない
        Refresh();
    }

    private void OnHostExited(string problem)
    {
        _connection = null;
        _hostProblem = problem;
        (Devices, _selectedDevice, CanRequestTrust) = ([], null, false);
        ResultText = "";
        if (_tracker.IsBusy || Status == LocationStatus.Set)
            _tracker.Lost(LocationStatus.Unknown);
        Refresh();
    }

    // --- 設定と解除 ---

    private Task SetAsync()
    {
        if (SetDisabledReason.Length > 0 || Candidate is not { } coordinate)
            return Task.CompletedTask;
        return _setting = SendSetAsync(_host!, _connection!, coordinate);
    }

    private async Task SendSetAsync(IDeviceHost host, DeviceConnection connection, GeoCoordinate coordinate)
    {
        var fingerprint = connection.Device.Fingerprint;
        try
        {
            _recovery.Mark(fingerprint);
        }
        catch (IOException)
        {
            ResultText = "解除を忘れないための記録を読み書きできないため、位置を送りませんでした。ディスクの空きを確認し、アプリを起動し直してください。";
            Refresh();
            return;
        }

        _tracker.BeginSet(coordinate);
        ResultText = "設定しています…";
        Refresh();
        try
        {
            await host.SetAsync(connection.SessionId, coordinate, CancellationToken.None);
            _tracker.SetSucceeded();
            ResultText = Status == LocationStatus.Set
                ? "設定要求が成功しました。"
                : "iPhone との接続が切れたため、設定できたか確認できません。";
        }
        catch (DeviceHostException e)
        {
            _tracker.Failed(e.Location);
            ResultText = (Status == LocationStatus.Unknown ? "設定できたか確認できません。" : "設定できませんでした。") + e.Message;
        }

        ResolveIfCleared(fingerprint);
        Refresh();
    }

    private Task ClearAsync()
    {
        if (_clearing)
            return _clear;
        // 接続の切り替え中は、どの端末を解除するのか決まらない。
        if (!IsConnected || _connecting)
            return Task.CompletedTask;
        return _clear = SendClearAsync();
    }

    private async Task SendClearAsync()
    {
        _clearing = true;
        Refresh();
        try
        {
            await _setting; // 設定の途中なら、終わってから送る。順序が逆になると位置が残る
            if (_host is not { } host || _connection is not { } connection)
            {
                ResultText = "解除要求を送れませんでした。iPhone をつなぎ直してください。";
                return;
            }

            _tracker.BeginClear();
            ResultText = "解除要求を送っています…";
            Refresh();
            try
            {
                await host.ClearAsync(connection.SessionId, CancellationToken.None);
                _tracker.ClearSent();
                ResultText = Status == LocationStatus.ClearSent
                    ? "解除要求を送信しました。iPhone の地図で現在地を確認してください。"
                    : "解除要求が届いたか確認できません。iPhone をつなぎ直して、もう一度解除してください。";
            }
            catch (DeviceHostException e)
            {
                _tracker.Failed(e.Location);
                ResultText = "解除要求が届いたか確認できません。" + e.Message;
            }

            ResolveIfCleared(connection.Device.Fingerprint);
        }
        finally
        {
            _clearing = false;
            Refresh();
        }
    }

    private void ResolveIfCleared(string fingerprint)
    {
        if (!MayRemain)
            _recovery.Resolve(fingerprint);
    }

    /// <summary>読めなかった記録がどの端末のものか分からないので、利用者の確認だけで警告を消す。</summary>
    private void AcknowledgeRecord()
    {
        _recovery.AcknowledgeUnreadable();
        _unreadableRecord = false;
        Refresh();
    }

    // --- 終了 ---

    public ExitState ExitState { get; private set; }

    /// <summary>終了の途中経過か、終了できなかった理由。選択肢を出した後の接続の変化にも追従する。</summary>
    public string ExitMessage
    {
        get
        {
            if (ExitState != ExitState.Failed)
                return _exitProgress;
            if (_exitWrongDevice)
                return "別の iPhone に接続しています。前の iPhone には、設定した位置が残っている可能性があります。その iPhone をつないで解除してください。";
            if (!MayRemain)
                return "終了の処理が終わりませんでした。「再試行」を押すか、「未確認のまま終了」で閉じてください。";
            if (IsConnected)
                return "解除要求を送信できたか確認できません。iPhone に、設定した位置が残っている可能性があります。「再試行」で解除をやり直せます。";
            return _starting || _hostProblem is not null
                ? "iPhone との通信プログラムが応答しないため、解除できません。設定した位置が残っている可能性があります。少し待ってから再試行してください。"
                : "iPhone に接続していないため、解除できません。設定した位置が残っている可能性があります。つなぎ直してから再試行してください。";
        }
    }

    /// <summary>位置が残っている可能性があれば解除を試み、終わったら <see cref="CloseRequested"/> を出す。</summary>
    public async Task ExitAsync()
    {
        if (ExitState == ExitState.Working)
            return;
        (ExitState, _exitProgress, _exitWrongDevice) = (ExitState.Working, "終了しています…", false);
        Refresh();
        var closing = false;
        try
        {
            closing = await PrepareExitAsync();
        }
        catch (Exception)
        {
            // 予期しない失敗でも、終了中の表示のまま閉じられなくなることを避ける。
        }

        if (!closing)
        {
            ExitState = ExitState.Failed;
            Refresh();
            return;
        }

        CloseRequested?.Invoke();
    }

    private async Task<bool> PrepareExitAsync()
    {
        var afterSet = !_setting.IsCompleted;
        await _setting;
        if (MayRemain || _clearing)
        {
            _exitProgress = "位置情報を解除しています…";
            Refresh();
            using var limit = new CancellationTokenSource();
            var clearing = ClearForExitAsync(afterSet, limit.Token);
            if (await Task.WhenAny(clearing, Task.Delay(ExitLimit)) != clearing)
            {
                limit.Cancel(); // 選択肢を出した後に、勝手に解除を始めない
                return false;
            }

            if (!await clearing)
                return false;
        }

        if (_host is { } host)
        {
            try
            {
                await host.ShutdownAsync(CancellationToken.None);
            }
            catch (DeviceHostException)
            {
                await host.DisposeAsync();
            }
        }

        return true;
    }

    private async Task<bool> ClearForExitAsync(bool afterSet, CancellationToken limit)
    {
        var target = _trackedFingerprint;
        var restarted = _starting || _hostProblem is not null;
        if (_hostProblem is not null)
            await StartAsync();
        // 起動し直した直後や、設定の時間切れで接続を捨てた直後は、自動で接続するまで少しかかる。
        var step = TimeSpan.FromMilliseconds(100);
        for (var waited = TimeSpan.Zero; !IsConnected && !limit.IsCancellationRequested; waited += step)
        {
            var reconnecting = _starting || _connecting || (restarted && _hostProblem is null)
                || (afterSet && waited < ReconnectAfterSet);
            if (!reconnecting)
                break;
            await Task.Delay(step, CancellationToken.None);
        }

        if (limit.IsCancellationRequested)
            return false;
        // 待つ間に別の端末へ切り替わったら、その端末を解除しても元の端末の位置は残る。
        if (_trackedFingerprint == target)
            await ClearAsync();
        _exitWrongDevice = _trackedFingerprint != target;
        return !_exitWrongDevice && !MayRemain;
    }

    private void CancelExit()
    {
        if (ExitState != ExitState.Failed)
            return;
        (ExitState, _exitProgress) = (ExitState.None, "");
        Refresh();
    }

    /// <summary>未確認のまま終了する。記録は残るので、次の起動で警告する。</summary>
    private async Task ForceExitAsync()
    {
        (ExitState, _exitProgress) = (ExitState.Working, "終了しています…");
        Refresh();
        if (_host is { } host)
            await host.DisposeAsync();
        CloseRequested?.Invoke();
    }

    /// <summary>項目どうしの関係が多いので、変化のたびに全体を知らせる。</summary>
    private void Refresh()
    {
        OnPropertyChanged(string.Empty);
        ConnectCommand.NotifyCanExecuteChanged();
        RequestTrustCommand.NotifyCanExecuteChanged();
        RestartHostCommand.NotifyCanExecuteChanged();
        SetCommand.NotifyCanExecuteChanged();
        ClearCommand.NotifyCanExecuteChanged();
    }
}
