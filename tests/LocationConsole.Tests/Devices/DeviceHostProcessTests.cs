using System.Diagnostics;
using LocationConsole.Core;
using LocationConsole.Core.Devices;
using LocationConsole.Devices;
using Microsoft.Extensions.Time.Testing;

namespace LocationConsole.Tests.Devices;

/// <summary>模擬の端末をつないだ本物の子プロセスで確かめる。</summary>
public sealed class DeviceHostProcessTests : IAsyncDisposable
{
    private static readonly CancellationToken Ct = TestContext.Current.CancellationToken;
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(30);
    private static readonly string Salt = new('a', 64);
    private readonly FakeTimeProvider _time = new();
    private readonly List<DeviceHostProcess> _hosts = [];

    public async ValueTask DisposeAsync()
    {
        foreach (var host in _hosts)
            await host.DisposeAsync();
    }

    [Fact]
    public async Task HappyPath_LeavesNoProcess()
    {
        var (host, session) = await Connect("normal");
        await host.SetAsync(session, Somewhere, Ct).WaitAsync(Limit, Ct);
        await host.ClearAsync(session, Ct).WaitAsync(Limit, Ct);
        await host.SetAsync(session, Somewhere, Ct).WaitAsync(Limit, Ct);
        var exited = 0;
        host.Exited += () => exited++;
        Assert.Equal(LocationStatus.ClearSent, await host.ShutdownAsync(Ct).WaitAsync(Limit, Ct));
        await AssertExited(host);
        Assert.Equal(0, exited);
    }

    [Fact]
    public async Task StderrFlood_DoesNotBlock()
    {
        var (host, session) = await Connect("stderr-flood");
        await host.SetAsync(session, Somewhere, Ct).WaitAsync(Limit, Ct);
        await host.SetAsync(session, Somewhere, Ct).WaitAsync(Limit, Ct);
    }

    [Fact]
    public async Task Hang_IsKilledAtTheLimit()
    {
        var (host, session) = await Connect("hang");
        var set = host.SetAsync(session, Somewhere, Ct);
        await Task.Delay(300, Ct); // 要求が届くのを待つ
        _time.Advance(TimeSpan.FromSeconds(16));
        var error = await Assert.ThrowsAsync<DeviceHostException>(() => set.WaitAsync(Limit, Ct));
        Assert.Equal(("HOST_EXITED", LocationStatus.Unknown), (error.Code, error.Location));
        await AssertExited(host);
    }

    [Fact]
    public async Task ShutdownOfHungHost_KillsItWithoutWaitingAgain()
    {
        var (host, session) = await Connect("hang");
        var set = host.SetAsync(session, Somewhere, Ct);
        await Task.Delay(300, Ct);
        var shutdown = host.ShutdownAsync(Ct);
        _time.Advance(TimeSpan.FromSeconds(16));
        var error = await Assert.ThrowsAsync<DeviceHostException>(() => shutdown.WaitAsync(TimeSpan.FromSeconds(5), Ct));
        Assert.Equal("HOST_EXITED", error.Code);
        await Assert.ThrowsAsync<DeviceHostException>(() => set);
        Assert.True(host.WasKilled);
        await AssertExited(host);
    }

    [Fact]
    public async Task Crash_IsReportedOnce()
    {
        var (host, session) = await Connect("crash-on-set");
        var exited = 0;
        host.Exited += () => Interlocked.Increment(ref exited);
        var error = await Assert.ThrowsAsync<DeviceHostException>(() => host.SetAsync(session, Somewhere, Ct).WaitAsync(Limit, Ct));
        Assert.Equal(("HOST_EXITED", LocationStatus.Unknown), (error.Code, error.Location));
        await AssertExited(host);
        Assert.Equal(1, exited);
    }

    [Fact]
    public async Task Dispose_EndsHostByClosingInput()
    {
        var (host, _) = await Connect("normal");
        await host.DisposeAsync().AsTask().WaitAsync(Limit, Ct);
        await AssertExited(host);
        Assert.False(host.WasKilled);
    }

    [Fact]
    public async Task MissingPython_IsExplained()
    {
        await using var host = new DeviceHostProcess(null, [], _time);
        var error = await Assert.ThrowsAsync<DeviceHostException>(() => host.StartAsync(Salt, Ct));
        Assert.Equal("HOST_MISSING", error.Code);
        Assert.Contains("入れ直し", error.Message);
    }

    [Fact]
    public void FindPython_PrefersTheBundledOne()
    {
        using var root = new TemporaryFolder();
        root.Touch("device-host", ".venv", "Scripts", "python.exe");
        var bundled = root.Touch("app", "device-host", "python", "python.exe");
        Assert.Equal(bundled, DeviceHostProcess.FindPython(Path.Combine(root.Root, "app")));
    }

    [Fact]
    public void FindPython_FallsBackToTheDevelopmentOne()
    {
        using var root = new TemporaryFolder();
        var development = root.Touch("device-host", ".venv", "Scripts", "python.exe");
        Assert.Equal(development, DeviceHostProcess.FindPython(Path.Combine(root.Root, "src", "bin")));
    }

    private sealed class TemporaryFolder : IDisposable
    {
        public string Root { get; } = Directory.CreateTempSubdirectory("LocationConsole").FullName;

        public string Touch(params string[] parts)
        {
            var file = Path.Combine([Root, .. parts]);
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file, "");
            return file;
        }

        public void Dispose() => Directory.Delete(Root, recursive: true);
    }

    private static GeoCoordinate Somewhere => GeoCoordinate.TryCreate(1.5, 2.5, out var c) ? c : default;

    private async Task<(DeviceHostProcess Host, string Session)> Connect(string scenario)
    {
        var python = DeviceHostProcess.FindPython(AppContext.BaseDirectory);
        Assert.NotNull(python);
        var script = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(python)!, "..", "..", "tests", "fake_host.py"));
        var host = new DeviceHostProcess(python, ["-I", "-X", "utf8", script, "--scenario", scenario], _time);
        _hosts.Add(host);
        var found = new TaskCompletionSource<DeviceInfo>();
        host.DevicesChanged += list =>
        {
            if (list.Devices.Count > 0)
                found.TrySetResult(list.Devices[0]);
        };
        await host.StartAsync(Salt, Ct).WaitAsync(Limit, Ct);
        var device = await found.Task.WaitAsync(Limit, Ct);
        return (host, (await host.OpenAsync(device.DeviceId, pair: false, Ct).WaitAsync(Limit, Ct)).SessionId);
    }

    private static async Task AssertExited(DeviceHostProcess host)
    {
        var id = Assert.NotNull(host.ProcessId);
        try
        {
            using var process = Process.GetProcessById(id);
            await process.WaitForExitAsync(Ct).WaitAsync(Limit, Ct);
        }
        catch (ArgumentException)
        {
            // すでに終了している。
        }
    }
}
