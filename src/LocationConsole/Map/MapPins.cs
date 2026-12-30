using LocationConsole.Core;
using Mapsui;
using Mapsui.Extensions;
using Mapsui.Layers;
using Mapsui.Manipulations;
using Mapsui.Styles;

namespace LocationConsole.Map;

/// <summary>候補（赤いピン）と、設定した位置（丸）の表示。色だけでなく形と文字でも区別する。</summary>
public sealed class MapPins
{
    private const double PinWidth = 30;
    private const double PinHeight = 40;

    private const string CandidatePin =
        "svg-content://<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"30\" height=\"40\" viewBox=\"0 0 30 40\">" +
        "<path d=\"M15 39C15 39 28 23 28 14A13 13 0 0 0 2 14C2 23 15 39 15 39Z\" fill=\"#D92D20\" stroke=\"#FFFFFF\" stroke-width=\"2\"/>" +
        "<circle cx=\"15\" cy=\"14\" r=\"5\" fill=\"#FFFFFF\"/></svg>";

    private const string ActiveMark =
        "svg-content://<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"32\" height=\"32\" viewBox=\"0 0 32 32\">" +
        "<circle cx=\"16\" cy=\"16\" r=\"13\" fill=\"#1A73E8\" fill-opacity=\"0.25\" stroke=\"#1A56DB\" stroke-width=\"3\"/>" +
        "<circle cx=\"16\" cy=\"16\" r=\"5\" fill=\"#1A56DB\" stroke=\"#FFFFFF\" stroke-width=\"2\"/></svg>";

    private const string PastMark =
        "svg-content://<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"32\" height=\"32\" viewBox=\"0 0 32 32\">" +
        "<circle cx=\"16\" cy=\"16\" r=\"13\" fill=\"#FFFFFF\" fill-opacity=\"0.6\" stroke=\"#5F6368\" stroke-width=\"3\" stroke-dasharray=\"5 4\"/>" +
        "<circle cx=\"16\" cy=\"16\" r=\"4\" fill=\"#5F6368\"/></svg>";

    private readonly MemoryLayer _active = new("設定した位置") { Style = null };
    private readonly MemoryLayer _candidate = new("候補")
    {
        Style = new ImageStyle
        {
            Image = new Image { Source = CandidatePin },
            RelativeOffset = new RelativeOffset(0, 0.5), // ピンの先端を地点に合わせる
        },
    };

    private (GeoCoordinate? Candidate, ActivePin? Active) _shown;

    public MapPins(Mapsui.Map map)
    {
        map.Layers.Add(_active);
        map.Layers.Add(_candidate);
    }

    public void Show(GeoCoordinate? candidate, ActivePin? active)
    {
        if (_shown.Candidate != candidate)
        {
            _candidate.Features = candidate is { } c ? [new PointFeature(MapProjection.ToMap(c))] : [];
            _candidate.DataHasChanged();
        }

        if (_shown.Active != active)
        {
            _active.Features = active is null ? [] : [ActiveFeature(active)];
            _active.DataHasChanged();
        }

        _shown = (candidate, active);
    }

    /// <summary>候補のピンの上なら、押した点からピンの先端までのずれを返す。</summary>
    public ScreenPosition? Grab(Viewport viewport, ScreenPosition pointer)
    {
        if (_shown.Candidate is not { } candidate)
            return null;
        var tip = viewport.WorldToScreen(MapProjection.ToMap(candidate));
        var offset = new ScreenPosition(tip.X - pointer.X, tip.Y - pointer.Y);
        return Math.Abs(offset.X) <= PinWidth / 2 && offset.Y is >= -4 and <= PinHeight ? offset : null;
    }

    private static PointFeature ActiveFeature(ActivePin active)
    {
        var feature = new PointFeature(MapProjection.ToMap(active.Coordinate));
        feature.Styles.Add(new ImageStyle { Image = new Image { Source = active.IsPast ? PastMark : ActiveMark } });
        feature.Styles.Add(new LabelStyle
        {
            Text = active.IsPast ? "過去の記録" : "設定中",
            Font = new Font { FontFamily = "Yu Gothic UI", Size = 13, Bold = true },
            ForeColor = Color.White,
            BackColor = new Brush(Color.FromString(active.IsPast ? "#5F6368" : "#1A56DB")),
            Offset = new Offset(0, 28),
        });
        return feature;
    }
}
