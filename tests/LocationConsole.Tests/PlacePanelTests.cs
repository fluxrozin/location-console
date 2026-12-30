using LocationConsole.Core;
using LocationConsole.Core.Places;
using LocationConsole.Core.Search;

namespace LocationConsole.Tests;

public sealed class PlacePanelTests : IDisposable
{
    private static readonly Place A = At("東京駅", 35.681236, 139.767125);
    private static readonly Place B = At("大阪城", 34.6873, 135.5259);
    private static readonly Place Polar = At("極の近く", 89, 0);

    private readonly string _directory = Directory.CreateTempSubdirectory("lc-panel-").FullName;
    private readonly List<GeoCoordinate> _picked = [];
    private readonly PlaceBook _book;
    private readonly PlacePanel _panel;

    public PlacePanelTests()
    {
        _book = PlaceBook.Load(FilePath);
        _panel = new PlacePanel(_book);
        _panel.Picked += c =>
        {
            _picked.Add(c);
            _panel.Candidate = c; // MainWindow と同じく、選んだ地点が候補になる
        };
    }

    private string FilePath => Path.Combine(_directory, "places.json");

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    // --- 選ぶ ---

    [Fact]
    public void PickedResult_GoesToHistory_AndStaysOpen()
    {
        Results(A, B);
        _panel.Pick(_panel.Rows[1]);
        Assert.Equal([B.Coordinate], _picked);
        Assert.Equal([B], _book.History);
        Assert.Equal(PanelKind.Results, _panel.Kind);
        Assert.Equal("出典", _panel.Note);
    }

    [Fact]
    public void TypedCoordinate_IsPickedButNotRemembered()
    {
        _panel.ShowResults(new PlaceSearchResult([A], "", IsTypedCoordinate: true), "");
        Assert.False(_panel.Rows[0].CanStar);
        _panel.Pick(_panel.Rows[0]);
        Assert.Equal([A.Coordinate], _picked);
        Assert.Empty(_book.History);
    }

    [Fact]
    public void UndisplayablePlace_IsNotPicked()
    {
        Results(Polar);
        _panel.Pick(_panel.Rows[0]);
        Assert.Empty(_picked);
        Assert.Empty(_book.History);
        Assert.Equal("この地点は極に近く、地図に表示できません。", _panel.Note);
    }

    [Fact]
    public void PickFromHistory_MovesToTop_AndCloses()
    {
        _book.AddHistory(A);
        _book.AddHistory(B);
        _panel.OpenHistory();
        Assert.Equal([B, A], _panel.Rows.Select(r => r.Place));
        _panel.Pick(_panel.Rows[1]);
        Assert.Equal([A, B], _book.History);
        Assert.Equal([A.Coordinate], _picked);
        Assert.Equal(PanelKind.Closed, _panel.Kind);
    }

    [Fact]
    public void PickFavorite_Closes_WithoutHistory()
    {
        _book.AddFavorite(A);
        _panel.ToggleFavorites();
        _panel.Pick(_panel.Rows[0]);
        Assert.Equal([A.Coordinate], _picked);
        Assert.Empty(_book.History);
        Assert.Equal(PanelKind.Closed, _panel.Kind);
    }

    // --- 開閉 ---

    [Fact]
    public void EmptyHistory_DoesNotOpen()
    {
        _panel.OpenHistory();
        Assert.Equal(PanelKind.Closed, _panel.Kind);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RemovingLastHistory_Closes(bool all)
    {
        _book.AddHistory(A);
        _panel.OpenHistory();
        if (all)
            _panel.ClearHistory();
        else
            _panel.Remove(_panel.Rows[0]);
        Assert.Empty(_book.History);
        Assert.Equal(PanelKind.Closed, _panel.Kind);
    }

    [Fact]
    public void FavoritesButton_Toggles()
    {
        _book.AddHistory(A);
        _panel.OpenHistory();
        _panel.ToggleFavorites();
        Assert.Equal(PanelKind.Favorites, _panel.Kind);
        Assert.Empty(_panel.Rows);
        Assert.Equal("お気に入りはまだありません。", _panel.Note);
        _panel.ToggleFavorites();
        Assert.Equal(PanelKind.Closed, _panel.Kind);
    }

    // --- お気に入り ---

    [Fact]
    public void Star_UpdatesRows()
    {
        Results(A, B);
        _panel.ToggleStar(_panel.Rows[1]);
        Assert.Equal([false, true], _panel.Rows.Select(r => r.IsFavorite));
        Assert.Equal([B], _book.Favorites);
        _panel.ToggleStar(_panel.Rows[1]);
        Assert.Equal([false, false], _panel.Rows.Select(r => r.IsFavorite));
        Assert.Empty(_book.Favorites);
        Assert.Equal("出典", _panel.Note);
    }

    [Fact]
    public void RemoveFavorite_KeepsPanelAndHistory()
    {
        _book.AddHistory(A);
        _book.AddFavorite(A);
        _panel.ToggleFavorites();
        _panel.Remove(_panel.Rows[0]);
        Assert.Empty(_book.Favorites);
        Assert.Equal([A], _book.History);
        Assert.Equal(PanelKind.Favorites, _panel.Kind);
        Assert.Equal("お気に入りはまだありません。", _panel.Note);
    }

    [Fact]
    public void Register_UsesPinAtConfirmation()
    {
        _panel.Candidate = A.Coordinate;
        _panel.ToggleFavorites();
        _panel.StartRegister();
        _panel.NameText = "集合場所";
        _panel.Candidate = B.Coordinate;
        _panel.ConfirmNameCommand.Execute(null);
        Assert.Equal([new Place("集合場所", "", B.Coordinate)], _book.Favorites);
        Assert.Equal(_book.Favorites, _panel.Rows.Select(r => r.Place));
        Assert.False(_panel.IsNaming);
        Assert.Empty(_panel.Note);
    }

    [Fact]
    public void Register_PrefillsPickedName()
    {
        Results(B);
        _panel.Pick(_panel.Rows[0]);
        _panel.ToggleFavorites();
        _panel.StartRegister();
        Assert.Equal("今の地点の名前", _panel.NamingLabel);
        Assert.Equal("大阪城", _panel.NameText);
        _panel.CancelNaming();
        _panel.Candidate = A.Coordinate;
        _panel.StartRegister();
        Assert.Empty(_panel.NameText);
        Assert.False(_panel.ConfirmNameCommand.CanExecute(null));
    }

    [Fact]
    public void TypedCoordinate_DoesNotPrefillName()
    {
        _panel.ShowResults(new PlaceSearchResult([A], "", IsTypedCoordinate: true), "");
        _panel.Pick(_panel.Rows[0]);
        _panel.ToggleFavorites();
        _panel.StartRegister();
        Assert.Empty(_panel.NameText);
    }

    [Fact]
    public void Register_NeedsNewDisplayablePin()
    {
        _book.AddFavorite(A);
        _panel.ToggleFavorites();
        Assert.False(_panel.CanRegister);
        _panel.Candidate = Polar.Coordinate;
        Assert.False(_panel.CanRegister);
        _panel.Candidate = A.Coordinate;
        Assert.False(_panel.CanRegister);
        Assert.Equal("今の地点は登録済みです", _panel.RegisterText);
        _panel.Candidate = B.Coordinate;
        Assert.True(_panel.CanRegister);
        Assert.Equal("＋ 今の地点を登録", _panel.RegisterText);
    }

    [Fact]
    public void PinRemovedWhileNaming_CannotConfirm()
    {
        _panel.Candidate = A.Coordinate;
        _panel.ToggleFavorites();
        _panel.StartRegister();
        _panel.NameText = "x";
        Assert.True(_panel.ConfirmNameCommand.CanExecute(null));
        _panel.Candidate = null;
        Assert.False(_panel.ConfirmNameCommand.CanExecute(null));
    }

    [Fact]
    public void Rename_ChangesOnlyName()
    {
        _book.AddFavorite(A);
        _panel.ToggleFavorites();
        _panel.StartRename(_panel.Rows[0]);
        Assert.Equal("「東京駅」の新しい名前", _panel.NamingLabel);
        Assert.Equal("東京駅", _panel.NameText);
        _panel.NameText = "集合場所";
        _panel.ConfirmNameCommand.Execute(null);
        Assert.Equal([A with { Name = "集合場所" }], _book.Favorites);
        Assert.Equal("集合場所", _panel.Rows[0].Place.Name);
    }

    [Fact]
    public void RemovingRenamedRow_EndsNaming()
    {
        _book.AddFavorite(A);
        _panel.ToggleFavorites();
        _panel.StartRename(_panel.Rows[0]);
        _panel.Remove(_panel.Rows[0]);
        Assert.False(_panel.IsNaming);
    }

    [Fact]
    public void CancelNaming_KeepsPanelOpen()
    {
        _panel.Candidate = A.Coordinate;
        _panel.ToggleFavorites();
        _panel.StartRegister();
        _panel.NameText = "x";
        _panel.CancelNaming();
        Assert.False(_panel.IsNaming);
        Assert.Empty(_book.Favorites);
        Assert.Equal(PanelKind.Favorites, _panel.Kind);
    }

    [Fact]
    public void SaveFailure_IsShownAndPanelStays()
    {
        _book.AddHistory(A);
        _book.AddHistory(B);
        _panel.OpenHistory();
        using (new FileStream(FilePath, FileMode.Open, FileAccess.Read, FileShare.Read))
            _panel.Pick(_panel.Rows[1]);
        Assert.Equal([A.Coordinate], _picked);
        Assert.Equal(PanelKind.History, _panel.Kind);
        Assert.StartsWith("履歴とお気に入りを保存できませんでした。", _panel.Note);
    }

    [Fact]
    public void RecoveredSave_ClosesHistoryAsUsual()
    {
        _book.AddHistory(A);
        _book.AddHistory(B);
        using (new FileStream(FilePath, FileMode.Open, FileAccess.Read, FileShare.Read))
            _book.AddFavorite(A);
        _panel.OpenHistory();
        _panel.Pick(_panel.Rows[1]);
        Assert.Empty(_panel.Note);
        Assert.Equal(PanelKind.Closed, _panel.Kind);
    }

    // --- お気に入りの絞り込み ---

    [Fact]
    public void Typing_ShowsMatchingFavorites()
    {
        _book.AddFavorite(A);
        _book.AddFavorite(B);
        _panel.Suggest("大阪");
        Assert.Equal(PanelKind.Suggestions, _panel.Kind);
        Assert.Equal(new PlaceRow(B, PanelKind.Suggestions, IsFavorite: true, CanStar: true, IsMatch: true), Assert.Single(_panel.Rows));
        _panel.Suggest("大阪x");
        Assert.Equal(PanelKind.Closed, _panel.Kind);
    }

    [Fact]
    public void TypingWithoutMatch_ClosesHistoryButKeepsResults()
    {
        _book.AddHistory(A);
        _panel.OpenHistory();
        _panel.Suggest("x");
        Assert.Equal(PanelKind.Closed, _panel.Kind);
        Results(A);
        _panel.Suggest("x");
        Assert.Equal(PanelKind.Results, _panel.Kind);
    }

    [Fact]
    public void PickSuggestion_Closes_WithoutHistory()
    {
        _book.AddFavorite(B);
        _panel.Suggest("大阪");
        _panel.Pick(_panel.Rows[0]);
        Assert.Equal([B.Coordinate], _picked);
        Assert.Empty(_book.History);
        Assert.Equal(PanelKind.Closed, _panel.Kind);
    }

    [Fact]
    public void Search_PutsMatchingFavoritesFirst_WithoutDuplicates()
    {
        var mine = B with { Name = "大阪の集合場所" };
        _book.AddFavorite(A);
        _book.AddFavorite(mine);
        var other = At("大阪駅", 34.7, 135.49);
        _panel.ShowResults(new PlaceSearchResult([other, B], "出典"), "出典", "大阪");
        Assert.Equal([mine, other], _panel.Rows.Select(r => r.Place));
        _panel.Pick(_panel.Rows[0]);
        Assert.Empty(_book.History); // お気に入りから選んでも、履歴には足さない
        Assert.Equal(PanelKind.Results, _panel.Kind);
        _panel.Pick(_panel.Rows[1]);
        Assert.Equal([other], _book.History);
    }

    [Fact]
    public void UnstarredMatch_StaysAndCanBeRestored()
    {
        _book.AddFavorite(B);
        _panel.Suggest("大阪");
        _panel.ToggleStar(_panel.Rows[0]);
        Assert.False(Assert.Single(_panel.Rows).IsFavorite);
        _panel.ToggleStar(_panel.Rows[0]);
        Assert.Equal([B], _book.Favorites);
    }

    [Fact]
    public void TypedCoordinate_DoesNotAffectMatchedFavorite()
    {
        var named = B with { Name = "35, 135 の近く" };
        _book.AddFavorite(named);
        _panel.ShowResults(new PlaceSearchResult([A], "", IsTypedCoordinate: true), "", "35, 135");
        Assert.Equal([true, false], _panel.Rows.Select(r => r.CanStar));
        _panel.Pick(_panel.Rows[0]);
        _panel.ToggleFavorites();
        _panel.StartRegister();
        Assert.Equal(named.Name, _panel.NameText);
    }

    private void Results(params Place[] places) => _panel.ShowResults(new PlaceSearchResult(places, "出典"), "出典");

    private static Place At(string name, double latitude, double longitude)
    {
        Assert.True(GeoCoordinate.TryCreate(latitude, longitude, out var c));
        return new Place(name, "", c);
    }
}
