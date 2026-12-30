using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace LocationConsole.Core;

/// <summary>座標の入力と表示。Windows の地域設定に左右されない。</summary>
public static partial class CoordinateText
{
    /// <summary>「数値, 数値」の形かどうか。範囲は確かめない。</summary>
    public static bool LooksLikePair(string text) => Pair().IsMatch(text);

    /// <summary>
    /// 読める形ではなくても、座標を書いたと思われる文か。現在地などを検索サービスへ送らないために使う。
    /// </summary>
    public static bool LooksLikeCoordinates(string text)
    {
        var normalized = text.Normalize(NormalizationForm.FormKC); // 全角の数字とカンマを半角にする
        return LooksLikePair(normalized)
            || (OnlyCoordinateCharacters().IsMatch(normalized)
                && (Decimals().Count(normalized) >= 2 || Degrees().Count(normalized) >= 2));
    }

    /// <summary>「35.681236, 139.767125」のような、緯度・経度の順の組を読む。</summary>
    public static bool TryParsePair(string text, out GeoCoordinate value)
    {
        value = default;
        return Pair().Match(text) is { Success: true } pair
            && TryParse(pair.Groups[1].Value, 90, out var latitude)
            && TryParse(pair.Groups[2].Value, 180, out var longitude)
            && GeoCoordinate.TryCreate(latitude, longitude, out value);
    }

    public static bool TryParseLatitude(string text, out double value) => TryParse(text, 90, out value);

    public static bool TryParseLongitude(string text, out double value) => TryParse(text, 180, out value);

    public static string Format(double degrees) => degrees.ToString("F6", CultureInfo.InvariantCulture);

    private static bool TryParse(string text, double limit, out double value)
    {
        value = 0;
        return Number().IsMatch(text)
            && double.TryParse(text, CultureInfo.InvariantCulture, out value)
            && Math.Abs(value) <= limit;
    }

    [GeneratedRegex(@"^\s*\(?\s*([+-]?[0-9]+(?:\.[0-9]+)?)\s*[,\s]\s*([+-]?[0-9]+(?:\.[0-9]+)?)\s*\)?\s*$")]
    private static partial Regex Pair();

    [GeneratedRegex(@"^[0-9\s.,、+\-−()°'""′″’”NSEWnsew北南東西緯経度分秒:：]+$")]
    private static partial Regex OnlyCoordinateCharacters();

    [GeneratedRegex(@"[0-9]+\.[0-9]+")]
    private static partial Regex Decimals();

    [GeneratedRegex("[0-9]\\s*[°度]")]
    private static partial Regex Degrees();

    // 指数表記や桁区切りは、意図しない値になりやすいので受け付けない。
    [GeneratedRegex(@"^\s*[+-]?[0-9]+(?:\.[0-9]+)?\s*$")]
    private static partial Regex Number();
}
