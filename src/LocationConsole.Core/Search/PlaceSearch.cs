using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace LocationConsole.Core.Search;

public sealed record Place(string Name, string Detail, GeoCoordinate Coordinate);

/// <param name="IsTypedCoordinate">検索ではなく、入力した座標を読んだだけの結果。</param>
public sealed record PlaceSearchResult(IReadOnlyList<Place> Places, string Attribution, bool IsTypedCoordinate = false);

/// <summary>検索先に接続できない、または応答を読めない。「見つからない」とは区別する。</summary>
public sealed class PlaceSearchException(Exception inner)
    : Exception("検索サービスに接続できませんでした。時間をおいて再度お試しください。", inner);

/// <summary>
/// 地名・施設名は Photon、番地付きの日本の住所は国土地理院で探す。見つからなければ、もう一方も試す。
/// </summary>
/// <remarks>利用者が検索を実行したときだけ呼ぶ。入力途中の自動検索には使わない。</remarks>
public sealed partial class PlaceSearch
{
    private const int MaxPlaces = 10;
    private const int MaxRemembered = 100;
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(10);

    private readonly HttpClient _client;
    private readonly string _userAgent;
    private readonly TimeProvider _time;
    private readonly Service _photon;
    private readonly Service _gsi;
    private readonly Dictionary<string, PlaceSearchResult> _remembered = [];

    public PlaceSearch(HttpClient client, string userAgent, TimeProvider time)
    {
        (_client, _userAgent, _time) = (client, userAgent, time);
        _photon = new Service(
            // 同じ駅名の歩道や出入口が上位を埋めるため除く。
            "https://photon.komoot.io/api/?q={0}&limit=20&lang=default" +
            "&osm_tag=!highway:footway&osm_tag=!highway:steps&osm_tag=!railway:subway_entrance",
            "検索: Photon（© OpenStreetMap contributors）",
            root => root.GetProperty("features"),
            DescribePhoton);
        _gsi = new Service(
            "https://msearch.gsi.go.jp/address-search/AddressSearch?q={0}",
            "検索: 国土地理院",
            root => root,
            p => (Text(p, "title"), ""));
    }

    public async Task<PlaceSearchResult> SearchAsync(string query, CancellationToken ct)
    {
        query = query.Trim();
        if (query.Length == 0)
            return new PlaceSearchResult([], "");
        // 座標の入力は手元で解釈し、外部へ送らない。
        if (CoordinateText.LooksLikePair(query))
            return new PlaceSearchResult(ParsePair(query), "", IsTypedCoordinate: true);
        if (CoordinateText.LooksLikeCoordinates(query))
            return new PlaceSearchResult([], "座標は「35.681236, 139.767125」のように、半角の数字で緯度、経度の順に入力してください。");

        lock (_remembered)
        {
            if (_remembered.TryGetValue(query, out var known))
                return known;
        }

        Service[] order = JapaneseAddress().IsMatch(query) ? [_gsi, _photon] : [_photon, _gsi];
        Exception? failure = null;
        foreach (var service in order)
        {
            try
            {
                var places = await AskAsync(service, query, ct).ConfigureAwait(false);
                if (places.Count > 0)
                    return Remember(query, new PlaceSearchResult(places, service.Attribution));
            }
            catch (Exception e) when (!ct.IsCancellationRequested && IsServiceFailure(e))
            {
                failure = e;
            }
        }

        if (failure is not null)
            throw new PlaceSearchException(failure);
        return Remember(query, new PlaceSearchResult([], ""));
    }

    private PlaceSearchResult Remember(string query, PlaceSearchResult result)
    {
        lock (_remembered)
        {
            if (_remembered.Count >= MaxRemembered)
                _remembered.Clear();
            _remembered[query] = result;
        }

        return result;
    }

    private async Task<List<Place>> AskAsync(Service service, string query, CancellationToken ct)
    {
        await service.WaitForTurnAsync(_time, ct).ConfigureAwait(false);

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(RequestTimeout);
        using var request = new HttpRequestMessage(
            HttpMethod.Get, string.Format(CultureInfo.InvariantCulture, service.Url, Uri.EscapeDataString(query)));
        request.Headers.TryAddWithoutValidation("User-Agent", _userAgent);
        using var response = await _client.SendAsync(request, timeout.Token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        using var json = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(timeout.Token).ConfigureAwait(false));

        var places = new List<Place>();
        foreach (var feature in service.Features(json.RootElement).EnumerateArray())
        {
            var point = feature.GetProperty("geometry").GetProperty("coordinates");
            var (name, detail) = service.Describe(feature.GetProperty("properties"));
            if (name.Length == 0 || !GeoCoordinate.TryCreate(point[1].GetDouble(), point[0].GetDouble(), out var c))
                continue;
            if (!places.Exists(p => p.Name == name && p.Detail == detail))
                places.Add(new Place(name, detail, c));
            if (places.Count == MaxPlaces)
                break;
        }

        return places;
    }

    private static bool IsServiceFailure(Exception e) => e is HttpRequestException or OperationCanceledException
        or IOException or JsonException or KeyNotFoundException or InvalidOperationException or IndexOutOfRangeException;

    private static (string Name, string Detail) DescribePhoton(JsonElement p)
    {
        var street = $"{Text(p, "street")} {Text(p, "housenumber")}".Trim();
        var name = Text(p, "name");
        var country = Text(p, "countrycode") == "JP" ? "" : Text(p, "country");
        string[] parts = [country, Text(p, "state"), Text(p, "city"), Text(p, "district"), Text(p, "locality"), name.Length > 0 ? street : ""];
        return (name.Length > 0 ? name : street, string.Join(' ', parts.Where(s => s.Length > 0).Distinct()));
    }

    private static string Text(JsonElement properties, string key) =>
        properties.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString()! : "";

    private static List<Place> ParsePair(string text) => CoordinateText.TryParsePair(text, out var c)
        ? [new Place("入力した座標", string.Create(CultureInfo.InvariantCulture, $"{c.Latitude}, {c.Longitude}"), c)]
        : [];

    // \d は全角数字にも一致する。
    [GeneratedRegex(@"[都道府県市区町村郡].*\d")]
    private static partial Regex JapaneseAddress();

    private sealed class Service(
        string url,
        string attribution,
        Func<JsonElement, JsonElement> features,
        Func<JsonElement, (string Name, string Detail)> describe)
    {
        private static readonly TimeSpan Interval = TimeSpan.FromSeconds(1);
        private readonly SemaphoreSlim _turn = new(1, 1);
        private DateTimeOffset _next = DateTimeOffset.MinValue;

        public string Url => url;

        public string Attribution => attribution;

        public Func<JsonElement, JsonElement> Features => features;

        public Func<JsonElement, (string Name, string Detail)> Describe => describe;

        /// <summary>配信元ごとに毎秒 1 件までに抑える。</summary>
        public async Task WaitForTurnAsync(TimeProvider time, CancellationToken ct)
        {
            await _turn.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                var wait = _next - time.GetUtcNow();
                // 時計が戻されても、待ちは 1 間隔までにする。
                if (wait > TimeSpan.Zero)
                    await Task.Delay(wait < Interval ? wait : Interval, time, ct).ConfigureAwait(false);
                _next = time.GetUtcNow() + Interval;
            }
            finally
            {
                _turn.Release();
            }
        }
    }
}
