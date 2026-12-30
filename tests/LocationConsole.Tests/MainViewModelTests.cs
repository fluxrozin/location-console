using LocationConsole.Core;
using LocationConsole.Core.Devices;
using LocationConsole.Tests.Devices;
using Microsoft.Extensions.Time.Testing;

namespace LocationConsole.Tests;

public sealed class MainViewModelTests : IDisposable
{
    private static readonly GeoCoordinate A = At(35.681236, 139.767125);
    private static readonly GeoCoordinate B = At(34.6873, 135.5259);

    private readonly FakeTimeProvider _time = new();
    private readonly string _directory = Directory.CreateTempSubdirectory("lc-vm-").FullName;
    private readonly List<FakeDeviceHost> _hosts = [];
    private RecoveryStore _recovery;
    private MainViewModel _vm;
    private int _closed;
    private Action<FakeDeviceHost> _onNewHost = _ => { };

    public MainViewModelTests() => (_recovery, _vm) = Restart();

    private FakeDeviceHost Host => _hosts[^1];

    private string RecoveryPath => Path.Combine(_directory, "recovery.json");

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    // --- 送信は明示的な操作だけ ---

    [Fact]
    public async Task BrowsingNeverSends()
    {
        await _vm.StartAsync();
        _vm.PickOnMap(A);
        Type("34.5", "135.5");
        _vm.CommitCoordinates();
        Assert.True(_vm.PastePair("1.5, 2.5"));
        _vm.CancelEdit();
        Host.Unplug(LocationStatus.Idle);
        Host.Announce(FakeDeviceHost.X);
        Assert.True(_vm.IsConnected);
        Assert.Empty(Host.Sent);
        Assert.Equal(0, Host.Count("clear"));
    }

    [Fact]
    public async Task DoubleClickSet_SendsOnce_AndKeepsPressedCoordinate()
    {
        await Connected(A);
        var reply = HoldSet();
        var first = _vm.SetCommand.ExecuteAsync(null);
        Assert.False(_vm.SetCommand.CanExecute(null));
        var second = _vm.SetCommand.ExecuteAsync(null);
        _vm.PickOnMap(B);
        reply.SetResult();
        await Task.WhenAll(first, second);
        Assert.Equal([A], Host.Sent);
        Assert.Equal(new ActivePin(A, IsPast: false), _vm.ActivePin);
        Assert.Equal(B, _vm.Candidate);
    }

    [Fact]
    public async Task RecordIsSavedBeforeSending()
    {
        await Connected(A);
        IReadOnlyCollection<string>? saved = null;
        Host.OnSet = () =>
        {
            saved = RecoveryStore.Load(RecoveryPath, _time).Unresolved;
            return Task.CompletedTask;
        };
        await _vm.SetCommand.ExecuteAsync(null);
        Assert.Equal(["fp-x"], saved);
    }

    [Fact]
    public async Task CannotSaveRecord_DoesNotSend()
    {
        await Connected(A);
        using (new FileStream(RecoveryPath, FileMode.Open, FileAccess.Read, FileShare.Read))
            await _vm.SetCommand.ExecuteAsync(null);
        Assert.Empty(Host.Sent);
        Assert.Contains("送りませんでした", _vm.ResultText);
        Assert.Equal(LocationStatus.Idle, _vm.Status);
    }

    // --- 設定、変更、解除 ---

    [Fact]
    public async Task A_B_Clear()
    {
        await Connected(A);
        await _vm.SetCommand.ExecuteAsync(null);
        Assert.Equal("設定要求が成功しました。", _vm.ResultText);
        Assert.NotEmpty(_vm.Reminder);
        _vm.PickOnMap(B);
        Assert.Equal(A, _vm.ActivePin?.Coordinate);
        await _vm.SetCommand.ExecuteAsync(null);
        Assert.Equal(B, _vm.ActivePin?.Coordinate);
        await _vm.ClearCommand.ExecuteAsync(null);
        Assert.Null(_vm.ActivePin);
        Assert.Equal("解除要求を送信しました。iPhone の地図で現在地を確認してください。", _vm.ResultText);
        Assert.Empty(_vm.Reminder);
        Assert.Empty(_recovery.Unresolved);
        Assert.Equal([A, B], Host.Sent);
    }

    [Fact]
    public async Task RejectedB_KeepsA_AndExplains()
    {
        await Connected(A);
        await _vm.SetCommand.ExecuteAsync(null);
        _vm.PickOnMap(B);
        Host.OnSet = () => throw new DeviceHostException("DEVICE_REJECTED", "拒否されました。", LocationStatus.Set);
        await _vm.SetCommand.ExecuteAsync(null);
        Assert.Equal(new ActivePin(A, IsPast: false), _vm.ActivePin);
        Assert.Contains("拒否されました。", _vm.ResultText);
        Assert.Equal(["fp-x"], _recovery.Unresolved);
    }

    [Fact]
    public async Task RejectedFirstSet_LeavesNoWarning()
    {
        await Connected(A);
        Host.OnSet = () => throw new DeviceHostException("DEVICE_REJECTED", "拒否されました。", LocationStatus.Idle);
        await _vm.SetCommand.ExecuteAsync(null);
        Assert.Empty(_recovery.Unresolved);
        Assert.Empty(_vm.WarningText);
    }

    [Fact]
    public async Task LostReply_MarksPastAndWarns()
    {
        await Connected(A);
        await _vm.SetCommand.ExecuteAsync(null);
        _vm.PickOnMap(B);
        Host.OnSet = () => throw new DeviceHostException("TIMEOUT", "応答がありません。", LocationStatus.Unknown);
        await _vm.SetCommand.ExecuteAsync(null);
        Assert.Equal(new ActivePin(A, IsPast: true), _vm.ActivePin);
        Assert.NotEmpty(_vm.WarningText);
    }

    [Fact]
    public async Task FailedClear_NeverSaysSent()
    {
        await Connected(A);
        await _vm.SetCommand.ExecuteAsync(null);
        Host.OnClear = () => throw new DeviceHostException("TIMEOUT", "応答がありません。", LocationStatus.Unknown);
        await _vm.ClearCommand.ExecuteAsync(null);
        Assert.DoesNotContain("送信しました", _vm.ResultText);
        Assert.Contains("応答がありません。", _vm.ResultText);
        Assert.Equal(["fp-x"], _recovery.Unresolved);
        Assert.True(_vm.ClearCommand.CanExecute(null));
    }

    [Fact]
    public async Task ClearWhileSetting_RunsAfterSet()
    {
        await Connected(A);
        var reply = HoldSet();
        var set = _vm.SetCommand.ExecuteAsync(null);
        Assert.True(_vm.ClearCommand.CanExecute(null));
        var clear = _vm.ClearCommand.ExecuteAsync(null);
        var again = _vm.ClearCommand.ExecuteAsync(null);
        Assert.Equal(0, Host.Count("clear"));
        reply.SetResult();
        await Task.WhenAll(set, clear, again);
        Assert.Equal(["set", "clear"], Host.Calls[^2..]);
        Assert.Equal(LocationStatus.ClearSent, _vm.Status);
    }

    [Fact]
    public async Task ClearWorksWithoutCandidateOrWithInputError()
    {
        await Connected(null);
        Type("abc", "");
        _vm.CommitCoordinates();
        Assert.True(_vm.ClearCommand.CanExecute(null));
        await _vm.ClearCommand.ExecuteAsync(null);
        Assert.Equal(1, Host.Count("clear"));
    }

    // --- 切断と再接続 ---

    [Fact]
    public async Task Unplug_WarnsUntilCleared()
    {
        await Connected(A);
        await _vm.SetCommand.ExecuteAsync(null);
        Host.Unplug(LocationStatus.Unknown);
        Assert.Contains("つなぎ直して", _vm.WarningText);
        Assert.Empty(_vm.ResultText); // 以前の「成功しました」を残さない
        Assert.Contains("可能性", _vm.WarningText); // 抜いた後は自然に戻ることもあり、断定できない
        Assert.Equal(new ActivePin(A, IsPast: true), _vm.ActivePin);
        Assert.False(_vm.ClearCommand.CanExecute(null));
        Assert.False(_vm.SetCommand.CanExecute(null));

        Host.Announce(FakeDeviceHost.X);
        Assert.True(_vm.IsConnected);
        Assert.True(_vm.EmphasizeClear);
        Assert.NotEmpty(_vm.WarningText);
        Assert.Single(Host.Sent);
        Assert.Equal(0, Host.Count("clear"));

        await _vm.ClearCommand.ExecuteAsync(null);
        Assert.Empty(_vm.WarningText);
        Assert.False(_vm.EmphasizeClear);
        Assert.Empty(_recovery.Unresolved);
    }

    [Fact]
    public async Task LostBeforeOpenReturns_IsNotConnected()
    {
        Host.OnOpen = _ =>
        {
            // 接続の応答より先に、切断の知らせが届いた場合。
            Host.RaiseDisconnected("s1");
            return Task.CompletedTask;
        };
        await _vm.StartAsync();
        Assert.False(_vm.IsConnected);
    }

    [Fact]
    public async Task OtherDevice_KeepsWarningForFirst()
    {
        await Connected(A);
        await _vm.SetCommand.ExecuteAsync(null);
        Host.Unplug(LocationStatus.Unknown);
        var opened = Host.Count("open");
        Host.Announce(FakeDeviceHost.Y);
        Assert.Equal(opened, Host.Count("open"));

        _vm.SelectedDevice = FakeDeviceHost.Y;
        await _vm.ConnectCommand.ExecuteAsync(null);
        Assert.True(_vm.IsConnected);
        Assert.False(_vm.EmphasizeClear);
        Assert.Null(_vm.ActivePin);
        Assert.Contains("別の iPhone", _vm.WarningText);
        await _vm.ClearCommand.ExecuteAsync(null);
        Assert.Equal(["fp-x"], _recovery.Unresolved);
        Assert.Contains("別の iPhone", _vm.WarningText);
    }

    [Fact]
    public async Task ReturningToFirstDevice_IsStillUnresolved()
    {
        await OtherDevice_KeepsWarningForFirst();
        Host.Unplug(LocationStatus.ClearSent);
        Host.Announce(FakeDeviceHost.X);
        await _vm.ConnectCommand.ExecuteAsync(null);
        Assert.Equal(LocationStatus.Unknown, _vm.Status);
        Assert.True(_vm.EmphasizeClear);
    }

    [Fact]
    public async Task TwoDevices_RequireChoice()
    {
        Host.Present = [FakeDeviceHost.X, FakeDeviceHost.Y];
        await _vm.StartAsync();
        Assert.Null(_vm.SelectedDevice);
        Assert.False(_vm.ConnectCommand.CanExecute(null));
        Assert.Equal(0, Host.Count("open"));
        _vm.SelectedDevice = FakeDeviceHost.Y;
        await _vm.ConnectCommand.ExecuteAsync(null);
        Assert.Equal("fp-y", _vm.ConnectedDevice?.Fingerprint);
        Host.Announce(FakeDeviceHost.X, FakeDeviceHost.Y);
        Assert.Equal("fp-y", _vm.SelectedDevice?.Fingerprint);
    }

    [Fact]
    public async Task DeviceCannotBeChangedWhileLocationMayRemain()
    {
        Host.Present = [FakeDeviceHost.X, FakeDeviceHost.Y];
        await _vm.StartAsync();
        _vm.SelectedDevice = FakeDeviceHost.X;
        await _vm.ConnectCommand.ExecuteAsync(null);
        Assert.True(_vm.CanChangeDevice);
        _vm.PickOnMap(A);
        await _vm.SetCommand.ExecuteAsync(null);
        Assert.False(_vm.CanChangeDevice);
        await _vm.ClearCommand.ExecuteAsync(null);
        Assert.True(_vm.CanChangeDevice);
    }

    [Fact]
    public async Task Untrusted_OffersTrustButton_AndIsNotRetriedAutomatically()
    {
        Host.OnOpen = pair => pair ? Task.CompletedTask : throw new DeviceHostException("NOT_TRUSTED", "信頼していません。");
        await _vm.StartAsync();
        Assert.True(_vm.CanRequestTrust);
        Assert.Contains("信頼していません。", _vm.DeviceStatusText);
        Host.Announce(FakeDeviceHost.X with { Name = "変わった" });
        Assert.Equal((1, 0), (Host.Count("open"), Host.Count("pair")));
        await _vm.RequestTrustCommand.ExecuteAsync(null);
        Assert.Equal(1, Host.Count("pair"));
        Assert.True(_vm.IsConnected);
        Assert.False(_vm.CanRequestTrust);
    }

    [Fact]
    public async Task Connected_ShowsLampAndShortText_OnlyWhileConnected()
    {
        Assert.False(_vm.ShowsConnectedLamp);
        await _vm.StartAsync();
        Assert.True(_vm.ShowsConnectedLamp);
        Assert.Equal("接続中", _vm.ConnectionText);
        Assert.Contains("iOS", _vm.DeviceDetail);
        Host.Unplug(LocationStatus.Idle);
        Assert.False(_vm.ShowsConnectedLamp);
        Assert.Equal("未接続", _vm.ConnectionText);
        Assert.Null(_vm.DeviceDetail);
    }

    [Fact]
    public async Task StatusMessage_ShowsTheMostNeededText()
    {
        await _vm.StartAsync();
        Assert.Contains("地点を選んで", _vm.StatusMessage);
        _vm.PickOnMap(A);
        Assert.Empty(_vm.StatusMessage);

        var reply = HoldSet();
        var setting = _vm.SetCommand.ExecuteAsync(null);
        Assert.Equal("設定しています…", _vm.StatusMessage);
        reply.SetResult();
        await setting;
        Assert.Equal("設定要求が成功しました。", _vm.StatusMessage);

        Type("95", "135");
        Assert.Contains("Enter", _vm.StatusMessage);
        _vm.CommitCoordinates();
        Assert.Equal(_vm.InputError, _vm.StatusMessage);

        _vm.CancelEdit();
        _vm.CancelEdit();
        Assert.Null(_vm.Candidate);
        await _vm.ClearCommand.ExecuteAsync(null);
        Assert.Contains("現在地を確認", _vm.StatusMessage); // 地点を選ぶ案内で隠さない

        Host.Unplug(LocationStatus.Idle);
        Assert.Equal(_vm.DeviceStatusText, _vm.StatusMessage);
        Assert.NotEmpty(_vm.StatusMessage);
    }

    [Fact]
    public async Task HostExit_IsUnknownAndRestartable()
    {
        await Connected(A);
        await _vm.SetCommand.ExecuteAsync(null);
        Host.Exit();
        Assert.Empty(_vm.ResultText);
        Assert.Contains("再起動", _vm.WarningText);
        Assert.Equal(LocationStatus.Unknown, _vm.Status);
        Assert.False(_vm.IsConnected);
        Assert.True(_vm.CanRestartHost);
        Assert.False(_vm.SetCommand.CanExecute(null));
        Assert.Single(_hosts);

        await _vm.RestartHostCommand.ExecuteAsync(null);
        Assert.Equal(2, _hosts.Count);
        Assert.True(_vm.IsConnected);
        Assert.False(_vm.CanRestartHost);
        Assert.Equal(LocationStatus.Unknown, _vm.Status);
        Assert.Empty(Host.Sent);

        _hosts[0].Announce(); // 古い通信プログラムからの遅れた知らせ
        Assert.True(_vm.IsConnected);
        Assert.NotEmpty(_vm.Devices);
    }

    [Fact]
    public async Task HostCannotStart_IsExplained()
    {
        Host.OnStart = () => throw new DeviceHostException(DeviceHostException.HostMissing, "起動できません。");
        await _vm.StartAsync();
        Assert.Contains("起動できません。", _vm.DeviceStatusText);
        Assert.True(_vm.CanRestartHost);
    }

    [Fact]
    public async Task UsbServiceProblem_IsShown()
    {
        await _vm.StartAsync();
        Host.Unplug(LocationStatus.Idle);
        Host.Fail("サービスに接続できません。");
        Assert.Contains("サービスに接続できません。", _vm.DeviceStatusText);
    }

    // --- 座標の入力 ---

    [Fact]
    public async Task InvalidInput_IsNotSentAndNotRounded()
    {
        await Connected(A);
        Type("90.00001", "139");
        Assert.False(_vm.SetCommand.CanExecute(null)); // 確定前の入力は送れない
        _vm.CommitCoordinates();
        Assert.Equal(("90.00001", "139"), (_vm.LatitudeText, _vm.LongitudeText));
        Assert.Contains("緯度", _vm.InputError);
        Assert.False(_vm.SetCommand.CanExecute(null));
        Assert.Equal(_vm.InputError, _vm.SetDisabledReason);
    }

    [Fact]
    public async Task ValidInput_BecomesCandidate()
    {
        await Connected(null);
        GeoCoordinate? centered = null;
        _vm.CenterRequested += c => centered = c;
        Type(" 1.5", "2.5 ");
        _vm.CommitCoordinates();
        Assert.Equal(At(1.5, 2.5), _vm.Candidate);
        Assert.Equal(At(1.5, 2.5), centered);
        Assert.Equal(("1.500000", "2.500000"), (_vm.LatitudeText, _vm.LongitudeText));
        Assert.True(_vm.SetCommand.CanExecute(null));
    }

    [Fact]
    public void CommitWithoutEdit_KeepsPrecision()
    {
        var precise = At(35.123456789, 139.123456789);
        _vm.PickOnMap(precise);
        _vm.CommitCoordinates();
        Assert.Equal(precise, _vm.Candidate);
        _vm.LongitudeText = "140";
        _vm.CommitCoordinates();
        Assert.Equal(At(35.123456789, 140), _vm.Candidate);
    }

    [Fact]
    public async Task BeyondMercator_CannotBeSet()
    {
        await Connected(null);
        Assert.True(_vm.PastePair("86, 10"));
        Assert.Contains("地図に表示できない", _vm.SetDisabledReason);
        Assert.False(_vm.SetCommand.CanExecute(null));
    }

    [Fact]
    public async Task CancelEdit_RestoresThenRemovesCandidate_AndNeverClears()
    {
        await Connected(A);
        Type("xyz", "1");
        _vm.CommitCoordinates();
        _vm.CancelEdit();
        Assert.Equal("35.681236", _vm.LatitudeText);
        Assert.Empty(_vm.InputError);
        Assert.Equal(A, _vm.Candidate);
        _vm.CancelEdit();
        Assert.Null(_vm.Candidate);
        Assert.Empty(_vm.LatitudeText);
        Assert.Equal(0, Host.Count("clear"));
    }

    [Fact]
    public void OrdinaryPaste_IsLeftToTextBox() => Assert.False(_vm.PastePair("35.5"));

    // --- 終了 ---

    [Fact]
    public async Task Exit_WhenIdle_ClosesWithoutClear()
    {
        await Connected(A);
        await _vm.ExitAsync();
        Assert.Equal(1, _closed);
        Assert.Equal((0, 1), (Host.Count("clear"), Host.Count("shutdown")));
    }

    [Fact]
    public async Task Exit_WhenSet_ClearsFirst()
    {
        await Connected(A);
        await _vm.SetCommand.ExecuteAsync(null);
        await _vm.ExitAsync();
        Assert.Equal(["clear", "shutdown"], Host.Calls[^2..]);
        Assert.Equal(1, _closed);
        Assert.Empty(_recovery.Unresolved);
    }

    [Fact]
    public async Task Exit_WhileSetting_WaitsThenClearsOnce()
    {
        await Connected(A);
        var reply = HoldSet();
        var set = _vm.SetCommand.ExecuteAsync(null);
        var exit = _vm.ExitAsync();
        var again = _vm.ExitAsync();
        Assert.Equal(ExitState.Working, _vm.ExitState);
        Assert.Equal(0, _closed);
        reply.SetResult();
        await Task.WhenAll(set, exit, again);
        Assert.Equal((1, 1), (Host.Count("clear"), _closed));
    }

    [Fact]
    public async Task Exit_WhenUnplugged_FailsAndKeepsRecord()
    {
        await Connected(A);
        await _vm.SetCommand.ExecuteAsync(null);
        Host.Unplug(LocationStatus.Unknown);
        await _vm.ExitAsync();
        Assert.Equal((ExitState.Failed, 0), (_vm.ExitState, _closed));
        Assert.Contains("つなぎ直して", _vm.ExitMessage);
        Assert.Contains("可能性", _vm.ExitMessage);

        _vm.CancelExitCommand.Execute(null);
        Assert.Equal((ExitState.None, 0), (_vm.ExitState, _closed));

        await _vm.ExitAsync();
        await _vm.ForceExitCommand.ExecuteAsync(null);
        Assert.Equal(1, _closed);
        Assert.Equal(["fp-x"], RecoveryStore.Load(RecoveryPath, _time).Unresolved);
    }

    [Fact]
    public async Task Exit_RetryAfterReplug_Clears()
    {
        await Connected(A);
        await _vm.SetCommand.ExecuteAsync(null);
        Host.Unplug(LocationStatus.Unknown);
        await _vm.ExitAsync();
        Host.Announce(FakeDeviceHost.X);
        await _vm.RetryExitCommand.ExecuteAsync(null);
        Assert.Equal((1, 1), (Host.Count("clear"), _closed));
    }

    [Fact]
    public async Task Exit_AfterHostDied_RestartsItToClear()
    {
        await Connected(A);
        await _vm.SetCommand.ExecuteAsync(null);
        Host.Exit();
        await _vm.ExitAsync();
        Assert.Equal(2, _hosts.Count);
        Assert.Equal((1, 1), (Host.Count("clear"), _closed));
    }

    [Fact]
    public async Task Restart_AfterUnconfirmedExit_WarnsUntilCleared()
    {
        await Connected(A);
        await _vm.SetCommand.ExecuteAsync(null);
        (_recovery, _vm) = Restart();
        Assert.Contains("前回", _vm.WarningText);
        await _vm.StartAsync();
        Assert.Equal(LocationStatus.Unknown, _vm.Status);
        Assert.True(_vm.EmphasizeClear);
        Assert.Empty(Host.Sent);
        Assert.Equal(0, Host.Count("clear"));
        await _vm.ClearCommand.ExecuteAsync(null);
        Assert.Empty(_vm.WarningText);
    }

    [Fact]
    public void UnreadableRecord_Warns()
    {
        File.WriteAllText(RecoveryPath, "{");
        (_recovery, _vm) = Restart();
        Assert.Contains("記録を読めませんでした", _vm.WarningText);
    }

    [Fact]
    public async Task UnreadableRecord_WarnsUntilAcknowledged()
    {
        File.WriteAllText(RecoveryPath, "{");
        (_recovery, _vm) = Restart();
        await Connected(A);
        await _vm.ClearCommand.ExecuteAsync(null); // どの iPhone の記録だったか分からないので、解除だけでは消せない
        Assert.True(_vm.HasUnreadableRecord);
        (_recovery, _vm) = Restart();
        Assert.Contains("記録を読めませんでした", _vm.WarningText);
        _vm.AcknowledgeRecordCommand.Execute(null);
        Assert.Empty(_vm.WarningText);
        (_recovery, _vm) = Restart();
        Assert.Empty(_vm.WarningText);
    }

    // --- 端末の切り替え ---

    [Fact]
    public async Task SelectingAnotherDevice_BlocksSetUntilConnected()
    {
        await Connected(A);
        Host.Announce(FakeDeviceHost.X, FakeDeviceHost.Y);
        _vm.SelectedDevice = FakeDeviceHost.Y;
        Assert.Contains("接続", _vm.SetDisabledReason);
        await _vm.SetCommand.ExecuteAsync(null);
        Assert.Empty(Host.Sent);
        await _vm.ConnectCommand.ExecuteAsync(null);
        Assert.Equal(FakeDeviceHost.Y, _vm.ConnectedDevice);
        Assert.True(_vm.SetCommand.CanExecute(null));
    }

    [Fact]
    public async Task Clear_IsRefusedWhileSwitchingDevice()
    {
        await Connected(A);
        Host.Announce(FakeDeviceHost.X, FakeDeviceHost.Y);
        _vm.SelectedDevice = FakeDeviceHost.Y;
        var open = new TaskCompletionSource();
        Host.OnOpen = _ => open.Task;
        var connect = _vm.ConnectCommand.ExecuteAsync(null);
        Assert.False(_vm.ClearCommand.CanExecute(null));
        await _vm.ClearCommand.ExecuteAsync(null);
        open.SetResult();
        await connect;
        Assert.Equal(0, Host.Count("clear"));
        Assert.True(_vm.ClearCommand.CanExecute(null));
    }

    [Fact]
    public async Task ReplyAfterDisconnect_IsNotShownAsSuccess()
    {
        await Connected(A);
        var reply = HoldSet();
        var set = _vm.SetCommand.ExecuteAsync(null);
        Host.Unplug(LocationStatus.Unknown);
        reply.SetResult();
        await set;
        Assert.Equal(LocationStatus.Unknown, _vm.Status);
        Assert.DoesNotContain("成功", _vm.ResultText);
    }

    // --- 終了の期限と対象 ---

    [Fact]
    public async Task Exit_RestartedHostHangs_OffersChoicesAtTheLimit()
    {
        (_recovery, _vm) = Restart(TimeSpan.FromMilliseconds(300));
        await Connected(A);
        await _vm.SetCommand.ExecuteAsync(null);
        Host.Exit();
        var start = new TaskCompletionSource();
        _onNewHost = h => h.OnStart = () => start.Task;
        await _vm.ExitAsync().WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.Equal((ExitState.Failed, 0), (_vm.ExitState, _closed));

        // 期限の後に起動が終わっても、勝手に解除しない。
        start.SetResult();
        await Task.Delay(300, TestContext.Current.CancellationToken);
        Assert.True(_vm.IsConnected);
        Assert.Equal(0, Host.Count("clear"));
        Assert.DoesNotContain("つなぎ直して", _vm.ExitMessage);
        await _vm.RetryExitCommand.ExecuteAsync(null);
        Assert.Equal((1, 1), (Host.Count("clear"), _closed));
    }

    [Fact]
    public async Task Exit_ClearHangs_OffersChoices_ThenRetryWaitsForTheSameClear()
    {
        (_recovery, _vm) = Restart(TimeSpan.FromMilliseconds(300));
        await Connected(A);
        await _vm.SetCommand.ExecuteAsync(null);
        var clear = new TaskCompletionSource();
        Host.OnClear = () => clear.Task;
        await _vm.ExitAsync().WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.Equal((ExitState.Failed, 0), (_vm.ExitState, _closed));
        var retry = _vm.RetryExitCommand.ExecuteAsync(null);
        clear.SetResult();
        await retry;
        Assert.Equal((1, 1), (Host.Count("clear"), _closed));
    }

    [Fact]
    public async Task Exit_WhileConnectingToAnotherDevice_DoesNotClearTheWrongOne()
    {
        await Connected(A);
        await _vm.SetCommand.ExecuteAsync(null);
        Host.Unplug(LocationStatus.Unknown);
        Host.Announce(FakeDeviceHost.Y);
        var open = new TaskCompletionSource();
        Host.OnOpen = _ => open.Task;
        var connect = _vm.ConnectCommand.ExecuteAsync(null);
        var exit = _vm.ExitAsync();
        open.SetResult();
        await Task.WhenAll(connect, exit);
        Assert.Equal((0, 0), (Host.Count("clear"), _closed));
        Assert.Equal(ExitState.Failed, _vm.ExitState);
        Assert.Contains("別の iPhone", _vm.ExitMessage);
        Assert.Equal(["fp-x"], _recovery.Unresolved);
    }

    [Fact]
    public async Task Exit_SetTimedOut_WaitsForReconnectThenClears()
    {
        await Connected(A);
        var reply = HoldSet();
        var set = _vm.SetCommand.ExecuteAsync(null);
        var exit = _vm.ExitAsync();
        Host.Unplug(LocationStatus.Unknown); // DeviceHost が接続を捨てる。ケーブルはつながったまま
        reply.SetException(new DeviceHostException("TIMEOUT", "応答がありません。", LocationStatus.Unknown));
        await set;
        await Task.Delay(200, TestContext.Current.CancellationToken);
        Host.Announce(FakeDeviceHost.X);
        await exit.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.Equal((1, 1), (Host.Count("clear"), _closed));
    }

    [Fact]
    public async Task Exit_UnexpectedError_StillOffersChoices()
    {
        await Connected(A);
        await _vm.SetCommand.ExecuteAsync(null);
        Host.OnClear = () => throw new InvalidOperationException();
        await _vm.ExitAsync();
        Assert.Equal((ExitState.Failed, 0), (_vm.ExitState, _closed));
        await _vm.ForceExitCommand.ExecuteAsync(null);
        Assert.Equal(1, _closed);
    }

    // --- 補助 ---

    private static GeoCoordinate At(double lat, double lon) => GeoCoordinate.TryCreate(lat, lon, out var c) ? c : default;

    private (RecoveryStore, MainViewModel) Restart(TimeSpan? exitLimit = null)
    {
        var recovery = RecoveryStore.Load(RecoveryPath, _time);
        _hosts.Add(new FakeDeviceHost());
        var used = false;
        var vm = new MainViewModel(
            () =>
            {
                if (used)
                {
                    _hosts.Add(new FakeDeviceHost());
                    _onNewHost(Host);
                }

                used = true;
                return Host;
            },
            recovery,
            action => action())
        {
            ExitLimit = exitLimit ?? TimeSpan.FromSeconds(10),
        };
        vm.CloseRequested += () => _closed++;
        return (recovery, vm);
    }

    private async Task Connected(GeoCoordinate? candidate)
    {
        await _vm.StartAsync();
        Assert.True(_vm.IsConnected);
        if (candidate is { } c)
            _vm.PickOnMap(c);
    }

    private void Type(string latitude, string longitude) => (_vm.LatitudeText, _vm.LongitudeText) = (latitude, longitude);

    private TaskCompletionSource HoldSet()
    {
        var reply = new TaskCompletionSource();
        Host.OnSet = () => reply.Task;
        return reply;
    }
}
