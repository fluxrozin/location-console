using System.Diagnostics;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Navigation;
using System.Windows.Threading;
using LocationConsole.Core;
using LocationConsole.Core.Search;
using LocationConsole.Map;
using Mapsui;
using Mapsui.Extensions;
using Mapsui.Manipulations;

namespace LocationConsole;

/// <summary>地図、検索、入力の受け付け。端末の操作と状態は <see cref="MainViewModel"/> が持つ。</summary>
public partial class MainWindow : Window
{
    private const long TileCacheBytes = 256L * 1024 * 1024;
    private const double InitialResolution = 9.554628535647032; // ズーム 14

    private const double PlaceResolution = 2.388657133911758; // ズーム 16

    private readonly TileProvider _provider = TileProvider.OpenStreetMap;
    private readonly TileCacheHandler _tiles;
    private readonly HttpClient _tileClient;
    private readonly HttpClient _searchClient = new();
    private readonly PlaceSearch _search;
    private readonly DispatcherTimer _blockTimer = new();
    private readonly MainViewModel _model;
    private readonly PlacePanel _places;
    private readonly MapPins _pins;
    private CancellationTokenSource? _searching;
    private ScreenPosition? _dragOffset; // 候補のピンをつかんでいる間、押した点から先端までのずれ
    private bool _grabbed;
    private bool _canClose;
    private string _announcedStatus = "";
    private string _announcedWarning = "";
    private string _announcedNote = "";

    public MainWindow(MainViewModel model, PlacePanel places, string tileDirectory)
    {
        (_model, _places) = (model, places);
        DataContext = model;
        InitializeComponent();
        places.PropertyChanged += (_, _) => OnPlacesChanged(); // 一覧が隠れる前にフォーカスを移すため、結び付けより先に受け取る
        places.Picked += OnPlacePicked;
        ResultPanel.DataContext = places;
        _search = new PlaceSearch(_searchClient, TileLayerFactory.UserAgent, TimeProvider.System);

        _tiles = new TileCacheHandler(tileDirectory, TileCacheBytes, TimeProvider.System, new SocketsHttpHandler());
        _tiles.BlockedChanged += (_, _) => Dispatcher.BeginInvoke(ShowBlocked);
        _tileClient = new HttpClient(_tiles);
        _blockTimer.Tick += (_, _) =>
        {
            if (_tiles.BlockedUntil > DateTimeOffset.UtcNow)
                ShowBlocked(); // 1 日を超える停止は、区切って待つ
            else
                RetryTiles();
        };

        AttributionRun.Text = _provider.AttributionText;
        AttributionLink.NavigateUri = new Uri(_provider.AttributionUrl);

        var tileLayer = TileLayerFactory.Create(_provider, _tileClient);
        tileLayer.Attribution.Enabled = false; // 画面右下のリンクで常に表示している

        var map = new Mapsui.Map();
        map.Layers.Add(tileLayer);
        _pins = new MapPins(map);
        GeoCoordinate.TryCreate(35.681236, 139.767125, out var tokyoStation);
        map.Navigator.CenterOnAndZoomTo(MapProjection.ToMap(tokyoStation), InitialResolution);
        MapView.Map = map;
        MapView.MapTapped += OnMapTapped;
        MapView.MapPointerPressed += OnMapPressed;
        MapView.MapPointerMoved += OnMapMoved;
        MapView.MapPointerReleased += OnMapReleased;

        model.PropertyChanged += (_, _) => ShowModel();
        model.CenterRequested += c =>
        {
            if (c.IsDisplayable)
                MapView.Map.Navigator.CenterOn(MapProjection.ToMap(c));
        };
        model.CloseRequested += () => Dispatcher.BeginInvoke(() =>
        {
            AllowClose();
            Close();
        });
        foreach (var box in new[] { LatitudeBox, LongitudeBox })
            DataObject.AddPastingHandler(box, OnPasteCoordinate);
        Loaded += async (_, _) => await model.StartAsync();
        ShowModel();

        Closed += (_, _) =>
        {
            _blockTimer.Stop();
            _searching?.Cancel();
            _searchClient.Dispose();
            MapView.Dispose();
            _tileClient.Dispose();
        };
    }

    public void AllowClose() => _canClose = true;

    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        base.OnClosing(e);
        if (_canClose)
            return;
        // 位置を設定したまま閉じないよう、解除を済ませてから閉じる。
        e.Cancel = true;
        if (_model.ExitState == ExitState.None)
            _ = _model.ExitAsync();
    }

    private void ShowModel()
    {
        _pins.Show(_model.Candidate, _model.ActivePin);
        _places.Candidate = _model.Candidate;
        ClearButton.SetResourceReference(StyleProperty, _model.EmphasizeClear ? "AccentButtonStyle" : typeof(Button));
        SetButton.SetResourceReference(StyleProperty, _model.EmphasizeClear ? typeof(Button) : "AccentButtonStyle");
        Announce(StatusLine, _model.StatusMessage, ref _announcedStatus);
        Announce(WarningLine, _model.WarningText, ref _announcedWarning);
    }

    /// <summary>変わった文を読み上げソフトに知らせる。WPF は自動では知らせない。</summary>
    private void Announce(UIElement line, string text, ref string announced)
    {
        if (text == announced)
            return;
        announced = text;
        if (text.Length > 0)
        {
            Dispatcher.BeginInvoke(
                () => UIElementAutomationPeer.CreatePeerForElement(line)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged),
                DispatcherPriority.Background);
        }
    }

    /// <summary>安全な選択肢を既定にする。</summary>
    private void OnExitChoicesShown(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.NewValue is true)
            Dispatcher.BeginInvoke(() => CancelExitButton.Focus(), DispatcherPriority.Input);
    }

    private void OnMapTapped(object? sender, MapEventArgs e)
    {
        // お気に入りは、ピンを立てて登録するために開いたままにする。
        if (_places.Kind == PanelKind.History)
            _places.Close();
        // ピンをつかんで離しただけなら、クリックした点へ動かさない。
        if (_grabbed || e.GestureType != GestureType.SingleTap || !MapProjection.TryToGeo(e.WorldPosition, out var candidate))
            return;

        _model.PickOnMap(candidate);
        e.Handled = true;
    }

    private void OnMapPressed(object? sender, MapEventArgs e)
    {
        _dragOffset = _pins.Grab(MapView.Map.Navigator.Viewport, e.ScreenPosition);
        _grabbed = _dragOffset is not null;
        e.Handled = _grabbed;
    }

    private void OnMapMoved(object? sender, MapEventArgs e)
    {
        var viewport = MapView.Map.Navigator.Viewport;
        if (e.GestureType == GestureType.Hover)
        {
            _dragOffset = null; // 地図の外で離された
            MapView.Cursor = _pins.Grab(viewport, e.ScreenPosition) is null ? null : Cursors.SizeAll;
            return;
        }

        if (_dragOffset is not { } offset)
            return;
        e.Handled = true;
        var tip = viewport.ScreenToWorld(new ScreenPosition(e.ScreenPosition.X + offset.X, e.ScreenPosition.Y + offset.Y));
        if (MapProjection.TryToGeo(tip, out var candidate))
            _model.PickOnMap(candidate);
    }

    private void OnMapReleased(object? sender, MapEventArgs e)
    {
        e.Handled = _dragOffset is not null;
        _dragOffset = null;
    }

    private void OnCoordinateKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter)
            return;
        e.Handled = true; // 確定だけ。送信はしない
        _model.CommitCoordinates();
        ((TextBox)sender).SelectAll();
    }

    private void OnCoordinateLostFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        // 緯度と経度の間の移動では、もう一方が未入力でも誤りとしない。
        if (e.NewFocus != LatitudeBox && e.NewFocus != LongitudeBox)
            _model.CommitCoordinates();
    }

    private void OnPasteCoordinate(object sender, DataObjectPastingEventArgs e)
    {
        if (e.DataObject.GetData(DataFormats.UnicodeText) is string text && _model.PastePair(text))
            e.CancelCommand();
    }

    /// <summary>Enter の押しっぱなしで、何度も送らない。</summary>
    private void OnActionKeyDown(object sender, KeyEventArgs e) => e.Handled = e.IsRepeat && e.Key is Key.Enter or Key.Space;

    private void OnWindowKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape || _model.ExitState != ExitState.None)
            return;
        e.Handled = true;
        _model.CancelEdit();
    }

    private async void OnSearch(object sender, RoutedEventArgs e) => await SearchAsync();

    private async Task SearchAsync()
    {
        _searching?.Cancel();
        using var current = new CancellationTokenSource();
        _searching = current;
        var query = SearchBox.Text;
        ShowMessage("検索しています…");
        try
        {
            var result = await _search.SearchAsync(query, current.Token);
            if (_searching != current)
                return;
            if (string.IsNullOrWhiteSpace(SearchBox.Text))
                _places.Close();
            else
                _places.ShowResults(
                    result, result.Places.Count > 0 || result.Attribution.Length > 0 ? result.Attribution : "地図の検索では見つかりませんでした。", query);
        }
        catch (OperationCanceledException) when (current.IsCancellationRequested)
        {
            // 新しい検索か、別の一覧を開く操作か、画面を閉じる操作に置き換わった。
        }
        catch (PlaceSearchException error)
        {
            if (_searching == current)
                ShowMessage(error.Message);
        }
        finally
        {
            if (_searching == current)
                _searching = null;
        }

        void ShowMessage(string message) => _places.ShowResults(new PlaceSearchResult([], ""), message, query);
    }

    /// <summary>後から届いた結果で、ほかの一覧を置き換えないようにする。</summary>
    private void CancelSearch()
    {
        if (_searching is null)
            return;
        _searching.Cancel();
        _searching = null;
        _places.Close();
    }

    // --- 履歴とお気に入り ---

    private void OnPlacesChanged()
    {
        if (_places.Kind == PanelKind.Closed && ResultPanel.IsKeyboardFocusWithin)
            SearchBox.Focus();
        else if (!_places.IsNaming && NamingRow.IsKeyboardFocusWithin)
            FavoritesButton.Focus(); // 画面全体に移ると、次の Esc でピンが消える
        Announce(ResultNote, _places.Note, ref _announcedNote);
    }

    /// <summary>選んだ地点は候補になるだけで、端末へは送らない。</summary>
    private void OnPlacePicked(GeoCoordinate coordinate)
    {
        _model.PickOnMap(coordinate);
        MapView.Map.Navigator.CenterOnAndZoomTo(MapProjection.ToMap(coordinate), PlaceResolution);
    }

    private void OpenHistory()
    {
        if (SearchBox.Text.Length > 0 || _places.Kind == PanelKind.History)
            return;
        CancelSearch();
        _places.OpenHistory();
    }

    private void OnSearchBoxClick(object sender, MouseButtonEventArgs e) => OpenHistory();

    private void OnSearchBoxKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Down)
            OpenHistory();
    }

    private void OnSearchTextChanged(object sender, TextChangedEventArgs e)
    {
        if (_places.Kind == PanelKind.History && SearchBox.Text.Length == 0)
            return;
        _places.Suggest(SearchBox.Text);
        // 候補を選ぼうとしている間に、前の検索の結果で一覧が入れ替わらないようにする。
        if (_places.Kind == PanelKind.Suggestions && _searching is not null)
        {
            _searching.Cancel();
            _searching = null;
        }
    }

    private void OnToggleFavorites(object sender, RoutedEventArgs e)
    {
        CancelSearch();
        _places.ToggleFavorites();
    }

    private void OnPickResult(object sender, RoutedEventArgs e) => _places.Pick(RowOf(sender));

    private void OnToggleStar(object sender, RoutedEventArgs e) => ChangeRow(sender, _places.ToggleStar);

    private void OnRemovePlace(object sender, RoutedEventArgs e) => ChangeRow(sender, _places.Remove);

    private void OnClearHistory(object sender, RoutedEventArgs e) => _places.ClearHistory();

    private void OnStartRegister(object sender, RoutedEventArgs e)
    {
        _places.StartRegister();
        FocusNameBox();
    }

    private void OnStartRename(object sender, RoutedEventArgs e)
    {
        _places.StartRename(RowOf(sender));
        FocusNameBox();
    }

    private void OnCancelNaming(object sender, RoutedEventArgs e) => _places.CancelNaming();

    private void OnNamingKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true; // 入力だけをやめる。一覧もピンも残す
            _places.CancelNaming();
        }
        else if (e.Key == Key.Enter && e.OriginalSource == NameBox)
        {
            e.Handled = true;
            if (_places.ConfirmNameCommand.CanExecute(null))
                _places.ConfirmNameCommand.Execute(null);
        }
    }

    private void FocusNameBox() => Dispatcher.BeginInvoke(() =>
    {
        NameBox.Focus();
        NameBox.SelectAll();
    }, DispatcherPriority.Input);

    private static PlaceRow RowOf(object sender) => (PlaceRow)((FrameworkElement)sender).DataContext;

    /// <summary>行は作り直されるので、キーボードの位置を同じ行の同じボタンに戻す。</summary>
    private void ChangeRow(object sender, Action<PlaceRow> change)
    {
        var row = RowOf(sender);
        var index = _places.Rows.ToList().IndexOf(row);
        var button = ((FrameworkElement)sender).Name;
        change(row);
        Dispatcher.BeginInvoke(() =>
        {
            if (_places.Kind == PanelKind.Closed || ResultPanel.IsKeyboardFocusWithin)
                return;
            if (ResultList.ItemContainerGenerator.ContainerFromIndex(Math.Min(index, _places.Rows.Count - 1)) is ContentPresenter next)
                (next.ContentTemplate.FindName(button, next) as Button)?.Focus();
            else
                FavoritesButton.Focus();
        }, DispatcherPriority.Input);
    }

    /// <summary>ボタンを押すとフォーカスが次へ移るため、押しっぱなしで続けて削除や登録をしない。</summary>
    private void OnSearchPanelPreviewKeyDown(object sender, KeyEventArgs e) =>
        e.Handled = e.IsRepeat && e.Key is (Key.Enter or Key.Space) && e.OriginalSource is Button;

    private async void OnSearchPanelKeyDown(object sender, KeyEventArgs e)
    {
        // 日本語入力の確定の Enter は Key.ImeProcessed になるため、ここには来ない。
        if (e.Key == Key.Enter && e.OriginalSource == SearchBox)
        {
            e.Handled = true;
            SearchBox.SelectAll(); // 次の入力で置き換えられるようにする
            await SearchAsync();
        }
        else if (e.Key == Key.Escape)
        {
            e.Handled = true;
            CancelSearch();
            _places.Close();
            SearchBox.Focus();
        }
    }

    private void ShowBlocked()
    {
        _blockTimer.Stop();
        if (_tiles.BlockedUntil is { } until)
        {
            BlockedText.Text = $"地図の配信元に要求を断られたため、{until.ToLocalTime():HH:mm} まで取得を止めています。";
            BlockedBanner.Visibility = Visibility.Visible;
            // 配信元が極端に長い期限を返しても、タイマーの上限を超えないようにする。
            var wait = until - DateTimeOffset.UtcNow;
            _blockTimer.Interval = TimeSpan.FromSeconds(Math.Clamp(wait.TotalSeconds, 1, 86_400));
            _blockTimer.Start();
        }
        else
        {
            BlockedBanner.Visibility = Visibility.Collapsed;
        }
    }

    private void OnRetryTiles(object sender, RoutedEventArgs e) => RetryTiles();

    private void RetryTiles()
    {
        _blockTimer.Stop();
        _tiles.ResetBlock();
        MapView.Refresh();
    }

    private void OnOpenLink(object sender, RequestNavigateEventArgs e)
    {
        Process.Start(new ProcessStartInfo(e.Uri.AbsoluteUri) { UseShellExecute = true });
        e.Handled = true;
    }
}
