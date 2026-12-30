using System.Globalization;
using System.Text.Json;
using LocationConsole.Core.Search;

namespace LocationConsole.Core.Places;

/// <summary>
/// 最近選んだ地点とお気に入り。この PC のファイルにだけ残す。
/// </summary>
/// <remarks>保存に失敗しても例外は投げず、<see cref="Problem"/> で知らせる。位置の設定と解除を止めないため。</remarks>
public sealed class PlaceBook
{
    public const int MaxHistory = 20;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    private readonly string _path;
    private bool _readFailed; // 中身が残っているかもしれないファイルを、上書きしない

    private PlaceBook(string path) => _path = path;

    /// <summary>新しい順。</summary>
    public IReadOnlyList<Place> History { get; private set; } = [];

    /// <summary>登録順。座標ごとに 1 件。</summary>
    public IReadOnlyList<Place> Favorites { get; private set; } = [];

    /// <summary>読み書きの問題。なければ空。</summary>
    public string Problem { get; private set; } = "";

    public static PlaceBook Load(string path)
    {
        var book = new PlaceBook(path);
        try
        {
            if (File.Exists(path) && !book.TryRead())
            {
                var broken = Path.ChangeExtension(path, ".broken.json");
                File.Move(path, broken, overwrite: true);
                book.Problem = $"前回の履歴とお気に入りを読めなかったため、空で始めました。元のファイルは {Path.GetFileName(broken)} に残しています。";
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            book._readFailed = true;
            book.Problem = "履歴とお気に入りのファイルを開けませんでした。今回の変更は保存されません。アプリを起動し直してください。";
        }

        return book;
    }

    public bool IsFavorite(GeoCoordinate coordinate) => Favorites.Any(f => f.Coordinate == coordinate);

    /// <summary>名前か住所に、空白で区切った語をすべて含むもの。大文字と小文字、全角と半角、ひらがなとカタカナは区別しない。</summary>
    public IReadOnlyList<Place> FindFavorites(string query)
    {
        var words = query.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        return words.Length == 0 ? [] : [.. Favorites.Where(f => words.All(w => Contains(f.Name, w) || Contains(f.Detail, w)))];
    }

    /// <summary>先頭に足す。同じ地点があれば先頭へ移す。</summary>
    public void AddHistory(Place place)
    {
        if (string.IsNullOrWhiteSpace(place.Name))
            return;
        History = [.. History.Where(p => p != place).Prepend(place).Take(MaxHistory)];
        Save();
    }

    public void RemoveHistory(Place place)
    {
        History = [.. History.Where(p => p != place)];
        Save();
    }

    public void ClearHistory()
    {
        History = [];
        Save();
    }

    public void AddFavorite(Place place)
    {
        if (string.IsNullOrWhiteSpace(place.Name) || IsFavorite(place.Coordinate))
            return;
        Favorites = [.. Favorites, place with { Name = place.Name.Trim() }];
        Save();
    }

    public void RenameFavorite(GeoCoordinate coordinate, string name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return;
        Favorites = [.. Favorites.Select(f => f.Coordinate == coordinate ? f with { Name = name.Trim() } : f)];
        Save();
    }

    public void RemoveFavorite(GeoCoordinate coordinate)
    {
        Favorites = [.. Favorites.Where(f => f.Coordinate != coordinate)];
        Save();
    }

    private static bool Contains(string text, string word) => CultureInfo.InvariantCulture.CompareInfo.IndexOf(
        text, word, CompareOptions.IgnoreCase | CompareOptions.IgnoreWidth | CompareOptions.IgnoreKanaType) >= 0;

    private void Save()
    {
        if (_readFailed)
            return;
        var content = new Content([.. History.Select(Entry.From)], [.. Favorites.Select(Entry.From)]);
        try
        {
            AtomicFile.Write(_path, file => JsonSerializer.Serialize(file, content, Json));
            Problem = "";
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Problem = "履歴とお気に入りを保存できませんでした。アプリを閉じると、今回の変更は失われます。";
        }
    }

    private bool TryRead()
    {
        try
        {
            var content = JsonSerializer.Deserialize<Content>(AtomicFile.Read(_path), Json);
            if (content is not { History: { } history, Favorites: { } favorites })
                return false;
            (History, Favorites) = ([.. history.Select(ToPlace)], [.. favorites.Select(ToPlace)]);
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static Place ToPlace(Entry? entry) =>
        entry is { Name: { } name, Latitude: { } latitude, Longitude: { } longitude }
        && !string.IsNullOrWhiteSpace(name)
        && GeoCoordinate.TryCreate(latitude, longitude, out var coordinate)
            ? new Place(name, entry.Detail ?? "", coordinate)
            : throw new JsonException();

    private sealed record Content(List<Entry?>? History, List<Entry?>? Favorites);

    private sealed record Entry(string? Name, string? Detail, double? Latitude, double? Longitude)
    {
        public static Entry From(Place p) => new(p.Name, p.Detail, p.Coordinate.Latitude, p.Coordinate.Longitude);
    }
}
