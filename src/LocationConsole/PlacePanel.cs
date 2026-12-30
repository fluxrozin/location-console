using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LocationConsole.Core;
using LocationConsole.Core.Places;
using LocationConsole.Core.Search;

namespace LocationConsole;

public enum PanelKind
{
    Closed,

    /// <summary>入力中の文字に合うお気に入り。</summary>
    Suggestions,

    /// <summary>合うお気に入りと、その下に検索結果。</summary>
    Results,
    History,
    Favorites,
}

/// <param name="IsMatch">検索ではなく、お気に入りから見つけたもの。</param>
public sealed record PlaceRow(Place Place, PanelKind Kind, bool IsFavorite, bool CanStar, bool IsMatch = false);

/// <summary>
/// 検索欄の下に出す一覧。検索結果、履歴、お気に入りなどのうち 1 つだけを出す。
/// </summary>
/// <remarks>地点を選んでも候補になるだけで、端末へは送らない。</remarks>
public sealed class PlacePanel : ObservableObject
{
    private readonly PlaceBook _book;
    private PlaceSearchResult _result = new([], "");
    private IReadOnlyList<Place> _matches = []; // 登録を外しても押し直せるよう、見つけた時点のまま持つ
    private string _message = "";
    private GeoCoordinate? _candidate;
    private Place? _lastPicked; // 登録するときの名前の初期値に使う
    private Place? _renaming;
    private string _nameText = "";

    public PlacePanel(PlaceBook book)
    {
        _book = book;
        ConfirmNameCommand = new RelayCommand(ConfirmName, () => IsNaming && !string.IsNullOrWhiteSpace(NameText) && (_renaming is not null || CanRegister));
    }

    /// <summary>地点が選ばれた。候補にして、地図の中央に出してほしい。</summary>
    public event Action<GeoCoordinate>? Picked;

    public PanelKind Kind { get; private set; }

    public IReadOnlyList<PlaceRow> Rows { get; private set; } = [];

    /// <summary>結果の出典や案内と、保存の問題。</summary>
    public string Note
    {
        get
        {
            var message = Kind == PanelKind.Favorites && Rows.Count == 0 ? "お気に入りはまだありません。" : _message;
            return string.Join('\n', new[] { message, _book.Problem }.Where(s => s.Length > 0));
        }
    }

    /// <summary>地図の赤いピン。</summary>
    public GeoCoordinate? Candidate
    {
        get => _candidate;
        set
        {
            if (_candidate == value)
                return;
            _candidate = value;
            Refresh();
        }
    }

    public bool CanRegister => Candidate is { IsDisplayable: true } c && !_book.IsFavorite(c);

    public string RegisterText => Candidate is { } c && _book.IsFavorite(c) ? "今の地点は登録済みです" : "＋ 今の地点を登録";

    public bool IsNaming { get; private set; }

    public string NamingLabel => _renaming is { } place ? $"「{place.Name}」の新しい名前" : "今の地点の名前";

    public string NameText
    {
        get => _nameText;
        set
        {
            _nameText = value;
            Refresh();
        }
    }

    public RelayCommand ConfirmNameCommand { get; }

    /// <param name="query">検索した語。合うお気に入りを先頭に出す。</param>
    public void ShowResults(PlaceSearchResult result, string note, string query = "")
    {
        (_result, _matches) = (result, _book.FindFavorites(query));
        Show(PanelKind.Results, note);
    }

    /// <summary>入力中の文字に合うお気に入りを出す。この PC の中だけで探し、外部へは送らない。</summary>
    public void Suggest(string text)
    {
        var matches = _book.FindFavorites(text);
        if (matches.Count > 0)
        {
            _matches = matches;
            Show(PanelKind.Suggestions);
        }
        else if (Kind is PanelKind.Suggestions or PanelKind.History)
        {
            Close();
        }
    }

    public void OpenHistory()
    {
        if (_book.History.Count > 0)
            Show(PanelKind.History);
    }

    public void ToggleFavorites() => Show(Kind == PanelKind.Favorites ? PanelKind.Closed : PanelKind.Favorites);

    public void Close() => Show(PanelKind.Closed);

    public void Pick(PlaceRow row)
    {
        if (!row.Place.Coordinate.IsDisplayable)
        {
            _message = "この地点は極に近く、地図に表示できません。";
            Refresh();
            return;
        }

        var problem = _book.Problem;
        var typed = row.Kind == PanelKind.Results && !row.IsMatch && _result.IsTypedCoordinate;
        _lastPicked = typed ? null : row.Place;
        if (row.Kind != PanelKind.Favorites && !row.IsMatch && !typed)
            _book.AddHistory(row.Place);
        // 検索結果は見比べられるように残す。新しく保存に失敗したときも、知らせるために残す。
        if (row.Kind != PanelKind.Results && (_book.Problem.Length == 0 || _book.Problem == problem))
            Close();
        else
            ReloadRows();
        Picked?.Invoke(row.Place.Coordinate);
    }

    public void ToggleStar(PlaceRow row)
    {
        if (_book.IsFavorite(row.Place.Coordinate))
            _book.RemoveFavorite(row.Place.Coordinate);
        else
            _book.AddFavorite(row.Place);
        ReloadRows();
    }

    public void Remove(PlaceRow row)
    {
        if (row.Kind == PanelKind.Favorites)
        {
            _book.RemoveFavorite(row.Place.Coordinate);
            if (_renaming?.Coordinate == row.Place.Coordinate)
                EndNaming();
        }
        else
        {
            _book.RemoveHistory(row.Place);
        }

        CloseEmptyHistory();
    }

    public void ClearHistory()
    {
        _book.ClearHistory();
        CloseEmptyHistory();
    }

    public void StartRegister() =>
        StartNaming(null, _lastPicked is { } last && last.Coordinate == Candidate ? last.Name : "");

    public void StartRename(PlaceRow row) => StartNaming(row.Place, row.Place.Name);

    public void CancelNaming()
    {
        EndNaming();
        Refresh();
    }

    private void StartNaming(Place? renaming, string name)
    {
        (_renaming, _nameText, IsNaming) = (renaming, name, true);
        Refresh();
    }

    private void EndNaming() => (_renaming, _nameText, IsNaming) = (null, "", false);

    /// <summary>登録するのは、名前を確定した時点の赤いピンの地点。</summary>
    private void ConfirmName()
    {
        if (_renaming is { } place)
            _book.RenameFavorite(place.Coordinate, NameText);
        else if (Candidate is { } c)
            _book.AddFavorite(new Place(NameText, "", c));
        EndNaming();
        ReloadRows();
    }

    private void CloseEmptyHistory()
    {
        // 消したことを保存できなかったときは、知らせるために残す。
        if (Kind == PanelKind.History && _book.History.Count == 0 && _book.Problem.Length == 0)
            Close();
        else
            ReloadRows();
    }

    private void Show(PanelKind kind, string message = "")
    {
        (Kind, _message) = (kind, message);
        EndNaming();
        ReloadRows();
    }

    private void ReloadRows()
    {
        Rows = Kind switch
        {
            PanelKind.Suggestions => [.. MatchRows()],
            PanelKind.Results =>
            [
                .. MatchRows(),
                .. _result.Places.Where(p => _matches.All(m => m.Coordinate != p.Coordinate)).Select(p => Row(p, !_result.IsTypedCoordinate)),
            ],
            PanelKind.History => [.. _book.History.Select(p => Row(p, canStar: true))],
            PanelKind.Favorites => [.. _book.Favorites.Select(p => Row(p, canStar: false))],
            _ => [],
        };
        Refresh();
    }

    private IEnumerable<PlaceRow> MatchRows() => _matches.Select(p => Row(p, canStar: true) with { IsMatch = true });

    private PlaceRow Row(Place place, bool canStar) => new(place, Kind, _book.IsFavorite(place.Coordinate), canStar);

    private void Refresh()
    {
        OnPropertyChanged(string.Empty);
        ConfirmNameCommand.NotifyCanExecuteChanged();
    }
}
