using LocationConsole.Core;
using LocationConsole.Core.Devices;

namespace LocationConsole.Tests.Devices;

public sealed class LocationTrackerTests
{
    private static readonly GeoCoordinate A = At(1, 1);
    private static readonly GeoCoordinate B = At(2, 2);
    private readonly LocationTracker _tracker = new();

    [Fact]
    public void Set_Succeeds()
    {
        Assert.Equal(LocationStatus.Idle, _tracker.Status);
        _tracker.BeginSet(A);
        Assert.True(_tracker.IsBusy);
        Assert.Null(_tracker.LastSet);
        _tracker.SetSucceeded();
        AssertState(LocationStatus.Set, A, past: false);
    }

    [Fact]
    public void RejectedB_KeepsA()
    {
        Set(A);
        _tracker.BeginSet(B);
        _tracker.Failed(LocationStatus.Set);
        AssertState(LocationStatus.Set, A, past: false);
    }

    [Fact]
    public void TimedOutB_MakesAPast()
    {
        Set(A);
        _tracker.BeginSet(B);
        _tracker.Failed(LocationStatus.Unknown);
        AssertState(LocationStatus.Unknown, A, past: true);
    }

    [Fact]
    public void SuccessfulB_ReplacesA()
    {
        Set(A);
        Set(B);
        AssertState(LocationStatus.Set, B, past: false);
    }

    [Fact]
    public void Lost_ThenClear()
    {
        Set(A);
        _tracker.Lost(LocationStatus.Unknown);
        AssertState(LocationStatus.Unknown, A, past: true);
        _tracker.BeginClear();
        _tracker.ClearSent();
        AssertState(LocationStatus.ClearSent, null, past: false);
    }

    [Fact]
    public void FailedClear_IsUnknown()
    {
        Set(A);
        _tracker.BeginClear();
        _tracker.Failed(LocationStatus.Unknown);
        AssertState(LocationStatus.Unknown, A, past: true);
    }

    [Fact]
    public void RequestThatNeverReachedDevice_ChangesNothing()
    {
        Set(A);
        _tracker.BeginSet(B);
        _tracker.Failed(null);
        AssertState(LocationStatus.Set, A, past: false);
    }

    [Theory]
    [InlineData(LocationStatus.Idle)]
    [InlineData(null)]
    public void Unknown_IsOnlyResolvedByClear(LocationStatus? reported)
    {
        // 再起動した DeviceHost は、以前の設定を知らずに idle と答える。
        _tracker.Reset(LocationStatus.Unknown);
        _tracker.BeginSet(B);
        _tracker.Failed(reported);
        AssertState(LocationStatus.Unknown, null, past: false);
        _tracker.Lost(LocationStatus.Idle);
        Assert.Equal(LocationStatus.Unknown, _tracker.Status);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void LostDuringOperation_IsNotOverwrittenByLateSuccess(bool set)
    {
        if (set)
            _tracker.BeginSet(A);
        else
            _tracker.BeginClear();
        _tracker.Lost(LocationStatus.Unknown);
        if (set)
            _tracker.SetSucceeded();
        else
            _tracker.ClearSent();
        Assert.False(_tracker.IsBusy);
        Assert.Equal(LocationStatus.Unknown, _tracker.Status);
    }

    [Fact]
    public void OperationsDoNotOverlap()
    {
        _tracker.BeginSet(A);
        Assert.Throws<InvalidOperationException>(() => _tracker.BeginSet(B));
        Assert.Throws<InvalidOperationException>(_tracker.BeginClear);
        _tracker.SetSucceeded();
        AssertState(LocationStatus.Set, A, past: false);
        Assert.Throws<InvalidOperationException>(_tracker.SetSucceeded);
    }

    private static GeoCoordinate At(double lat, double lon) => GeoCoordinate.TryCreate(lat, lon, out var c) ? c : default;

    private void Set(GeoCoordinate c)
    {
        _tracker.BeginSet(c);
        _tracker.SetSucceeded();
    }

    private void AssertState(LocationStatus status, GeoCoordinate? last, bool past)
    {
        Assert.False(_tracker.IsBusy);
        Assert.Equal((status, last, past), (_tracker.Status, _tracker.LastSet, _tracker.LastSetIsPast));
    }
}
