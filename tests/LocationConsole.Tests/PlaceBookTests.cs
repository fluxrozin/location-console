using LocationConsole.Core;
using LocationConsole.Core.Places;
using LocationConsole.Core.Search;

namespace LocationConsole.Tests;

public sealed class PlaceBookTests : IDisposable
{
    private static readonly Place A = At("東京駅", "東京都 千代田区", 35.681236, 139.767125);
    private static readonly Place B = At("大阪城", "大阪府 大阪市", 34.6873, 135.5259);

    private readonly string _directory = Directory.CreateTempSubdirectory("lc-places-").FullName;

    private string FilePath => Path.Combine(_directory, "sub", "places.json");

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    [Fact]
    public void Changes_SurviveRestart()
    {
        var precise = At("細かい座標", "", 0.1 + 0.2, -179.99999999999997);
        var book = Load();
        book.AddHistory(A);
        book.AddHistory(precise);
        book.AddFavorite(precise);
        book.AddFavorite(B);
        var again = Load();
        Assert.Equal([precise, A], again.History);
        Assert.Equal([precise, B], again.Favorites);
        Assert.Empty(again.Problem);
        Assert.Single(Directory.GetFiles(Path.GetDirectoryName(FilePath)!));
    }

    [Fact]
    public void History_MovesSamePlaceToTop()
    {
        var book = Load();
        book.AddHistory(A);
        book.AddHistory(B);
        book.AddHistory(A);
        Assert.Equal([A, B], book.History);
    }

    [Fact]
    public void History_KeepsNewest20()
    {
        var book = Load();
        for (var i = 0; i <= PlaceBook.MaxHistory; i++)
            book.AddHistory(At($"地点{i}", "", i, i));
        Assert.Equal(20, book.History.Count);
        Assert.Equal("地点20", book.History[0].Name);
        Assert.Equal("地点1", book.History[^1].Name);
        Assert.Equal(book.History, Load().History);
    }

    [Fact]
    public void RemoveAndClearHistory_KeepFavorites()
    {
        var book = Load();
        book.AddFavorite(A);
        book.AddHistory(A);
        book.AddHistory(B);
        book.RemoveHistory(A);
        Assert.Equal([B], Load().History);
        book.ClearHistory();
        Assert.Empty(Load().History);
        Assert.Equal([A], Load().Favorites);
    }

    [Fact]
    public void Favorite_IsUniqueByCoordinate()
    {
        var book = Load();
        book.AddFavorite(A);
        book.AddFavorite(A with { Name = "別の名前" });
        Assert.Equal([A], book.Favorites);
        book.RemoveFavorite(A.Coordinate);
        Assert.Empty(Load().Favorites);
        Assert.False(book.IsFavorite(A.Coordinate));
    }

    [Fact]
    public void RenamedFavorite_KeepsOrderAndStar()
    {
        var book = Load();
        book.AddFavorite(A);
        book.AddFavorite(B);
        book.RenameFavorite(A.Coordinate, " 集合場所 ");
        Assert.Equal([A with { Name = "集合場所" }, B], Load().Favorites);
        Assert.True(book.IsFavorite(A.Coordinate));
    }

    [Fact]
    public void BlankName_IsIgnored()
    {
        var book = Load();
        book.AddFavorite(A);
        book.AddFavorite(B with { Name = " " });
        book.AddHistory(B with { Name = " " });
        book.RenameFavorite(A.Coordinate, " ");
        Assert.Equal([A], book.Favorites);
        Assert.Empty(book.History);
    }

    [Theory]
    [InlineData("{")]
    [InlineData("null")]
    [InlineData("""{"history":null,"favorites":[]}""")]
    [InlineData("""{"history":[null],"favorites":[]}""")]
    [InlineData("""{"history":[],"favorites":[{"name":null,"detail":"","latitude":1,"longitude":1}]}""")]
    [InlineData("""{"history":[],"favorites":[{"name":"x","detail":"","latitude":91,"longitude":1}]}""")]
    [InlineData("""{"history":[],"favorites":[{"name":"x","detail":""}]}""")]
    public void CorruptFile_IsSetAside(string content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        File.WriteAllText(FilePath, content);
        var book = Load();
        Assert.Empty(book.History);
        Assert.Empty(book.Favorites);
        Assert.Equal("前回の履歴とお気に入りを読めなかったため、空で始めました。元のファイルは places.broken.json に残しています。", book.Problem);
        Assert.Equal(content, File.ReadAllText(Path.Combine(_directory, "sub", "places.broken.json")));
        book.AddFavorite(A);
        Assert.Empty(book.Problem);
        Assert.Equal([A], Load().Favorites);
    }

    [Fact]
    public void LockedFile_IsNeverOverwritten()
    {
        Load().AddFavorite(A);
        PlaceBook book;
        using (new FileStream(FilePath, FileMode.Open, FileAccess.Read, FileShare.None))
            book = Load();
        const string problem = "履歴とお気に入りのファイルを開けませんでした。今回の変更は保存されません。アプリを起動し直してください。";
        Assert.Equal(problem, book.Problem);
        book.AddHistory(B);
        Assert.Equal([B], book.History);
        Assert.Equal(problem, book.Problem);
        Assert.Equal([A], Load().Favorites);
        Assert.Empty(Load().History);
    }

    [Fact]
    public void FailedSave_KeepsChangeAndRecovers()
    {
        var book = Load();
        book.AddHistory(A);
        using (new FileStream(FilePath, FileMode.Open, FileAccess.Read, FileShare.Read))
            book.AddFavorite(A);
        Assert.Equal([A], book.Favorites);
        Assert.Equal("履歴とお気に入りを保存できませんでした。アプリを閉じると、今回の変更は失われます。", book.Problem);
        book.AddFavorite(B);
        Assert.Empty(book.Problem);
        Assert.Equal([A, B], Load().Favorites);
    }

    [Theory]
    [InlineData("城", "大阪城")]
    [InlineData("大阪市", "大阪城")]
    [InlineData("大阪　城", "大阪城")]
    [InlineData("cafe", "ＣＡＦＥ ひまわり")]
    [InlineData("ヒマワリ", "ＣＡＦＥ ひまわり")]
    [InlineData("大阪 駅", null)]
    [InlineData(" ", null)]
    [InlineData("", null)]
    public void FindFavorites_LooksInNameAndDetail(string query, string? expected)
    {
        var book = Load();
        book.AddFavorite(A);
        book.AddFavorite(B);
        book.AddFavorite(At("ＣＡＦＥ ひまわり", "", 1, 1));
        book.AddHistory(At("名古屋城", "大阪市ではない", 2, 2)); // 履歴は探さない
        string[] names = expected is null ? [] : [expected];
        Assert.Equal(names, book.FindFavorites(query).Select(p => p.Name));
    }

    private static Place At(string name, string detail, double latitude, double longitude)
    {
        Assert.True(GeoCoordinate.TryCreate(latitude, longitude, out var c));
        return new Place(name, detail, c);
    }

    private PlaceBook Load() => PlaceBook.Load(FilePath);
}
