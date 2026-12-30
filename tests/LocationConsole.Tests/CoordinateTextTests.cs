using System.Globalization;
using LocationConsole.Core;

namespace LocationConsole.Tests;

public sealed class CoordinateTextTests : IDisposable
{
    private readonly CultureInfo _culture = CultureInfo.CurrentCulture;

    // 小数点がカンマの地域設定でも、結果が変わらないことを同時に確かめる。
    public CoordinateTextTests() => CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("de-DE");

    public void Dispose() => CultureInfo.CurrentCulture = _culture;

    [Theory]
    [InlineData("35.681236, 139.767125", 35.681236, 139.767125)]
    [InlineData("-33.8568 151.2153", -33.8568, 151.2153)]
    [InlineData("(35.5, -120)", 35.5, -120)]
    [InlineData("  0, 0 \r\n", 0, 0)]
    [InlineData("+1.5,2.5", 1.5, 2.5)]
    public void Pair_IsParsed(string text, double latitude, double longitude)
    {
        Assert.True(CoordinateText.TryParsePair(text, out var c));
        Assert.Equal((latitude, longitude), (c.Latitude, c.Longitude));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("139.767125, 35.681236")]
    [InlineData("35,681236 139,767125")]
    [InlineData("1,234.5")]
    [InlineData("NaN, 0")]
    [InlineData("Infinity, 0")]
    [InlineData("1e2, 0")]
    [InlineData("35.6")]
    [InlineData("35.6, 139.7, 5")]
    [InlineData("３５.６, １３９.７")]
    [InlineData("東京駅")]
    public void OtherText_IsRefused(string text) => Assert.False(CoordinateText.TryParsePair(text, out _));

    [Theory]
    [InlineData("90", true, true)]
    [InlineData(" -12.5 ", true, true)]
    [InlineData("90.0001", false, true)]
    [InlineData("180", false, true)]
    [InlineData("180.0001", false, false)]
    [InlineData("12,5", false, false)]
    [InlineData("1.234.5", false, false)]
    [InlineData("1e1", false, false)]
    [InlineData("", false, false)]
    [InlineData("NaN", false, false)]
    public void SingleValue_IsChecked(string text, bool latitude, bool longitude)
    {
        Assert.Equal(latitude, CoordinateText.TryParseLatitude(text, out _));
        Assert.Equal(longitude, CoordinateText.TryParseLongitude(text, out _));
    }

    [Fact]
    public void Format_UsesSixDigitsAndPoint() => Assert.Equal("35.681236", CoordinateText.Format(35.6812361));
}
