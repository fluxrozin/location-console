using System.ComponentModel;
using System.Diagnostics;
using LocationConsole.Core;
using LocationConsole.Core.Devices;

namespace LocationConsole.Devices;

/// <summary>DeviceHost の子プロセスを 1 個起動し、終了まで受け持つ。</summary>
/// <param name="python">Python の場所。見つからなければ null。</param>
public sealed class DeviceHostProcess(string? python, IReadOnlyList<string> arguments, TimeProvider time) : IDeviceHost
{
    public static readonly IReadOnlyList<string> DefaultArguments = ["-I", "-X", "utf8", "-m", "location_console_host"];

    // 標準入力を閉じると、子は最長 10 秒で解除を試みて終わる。
    private static readonly TimeSpan ExitLimit = TimeSpan.FromSeconds(12);

    private readonly Lock _lock = new();
    private Process? _process;
    private DeviceHostClient? _client;
    private bool _disposed;

    public event Action<DeviceList>? DevicesChanged;

    public event Action<string, LocationStatus>? Disconnected;

    public event Action? Exited;

    public int? ProcessId { get; private set; }

    public bool WasKilled { get; private set; }

    /// <summary>アプリに同梱した Python を探す。なければ上位のフォルダーをたどり、開発用の環境を探す。</summary>
    public static string? FindPython(string startDirectory)
    {
        var bundled = Path.Combine(startDirectory, "device-host", "python", "python.exe");
        if (File.Exists(bundled))
            return bundled;

        for (var directory = new DirectoryInfo(startDirectory); directory is not null; directory = directory.Parent)
        {
            var candidate = Path.Combine(directory.FullName, "device-host", ".venv", "Scripts", "python.exe");
            if (File.Exists(candidate))
                return candidate;
        }

        return null;
    }

    public async Task StartAsync(string salt, CancellationToken ct)
    {
        var client = Launch();
        await client.HelloAsync(salt, ct).ConfigureAwait(false);
    }

    public Task<DeviceConnection> OpenAsync(string deviceId, bool pair, CancellationToken ct) => Client.OpenAsync(deviceId, pair, ct);

    public Task SetAsync(string sessionId, GeoCoordinate coordinate, CancellationToken ct) => Client.SetAsync(sessionId, coordinate, ct);

    public Task ClearAsync(string sessionId, CancellationToken ct) => Client.ClearAsync(sessionId, ct);

    public async Task<LocationStatus> ShutdownAsync(CancellationToken ct)
    {
        Client.Exited -= OnClientExited; // 予定した終了なので知らせない
        try
        {
            return await Client.ShutdownAsync(ct).ConfigureAwait(false);
        }
        catch (DeviceHostException)
        {
            Kill(); // 解除に使える時間はもう過ぎている。同じだけ待ち直さない
            throw;
        }
        finally
        {
            await DisposeAsync().ConfigureAwait(false);
        }
    }

    public async ValueTask DisposeAsync()
    {
        lock (_lock)
        {
            if (_disposed)
                return;
            _disposed = true;
        }

        if (_client is null || _process is null)
            return;
        _client.Exited -= OnClientExited;
        try
        {
            _process.StandardInput.Close();
            // 実際の終了を待つので、テスト用の時計は使わない。
            await _process.WaitForExitAsync().WaitAsync(ExitLimit).ConfigureAwait(false);
        }
        catch (Exception e) when (e is TimeoutException or IOException)
        {
            Kill();
        }

        await _client.DisposeAsync().ConfigureAwait(false);
        _process.Dispose();
    }

    private DeviceHostClient Client =>
        _client ?? throw new DeviceHostException(DeviceHostException.HostExited, "iPhone との通信プログラムが動いていません。");

    private DeviceHostClient Launch()
    {
        const string help = "iPhone との通信プログラムを起動できません。アプリをインストーラーで入れ直してください。ソースから起動した場合は、README の手順で準備してください。";
        if (python is null)
            throw new DeviceHostException(DeviceHostException.HostMissing, help);

        var start = new ProcessStartInfo(python)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var argument in arguments)
            start.ArgumentList.Add(argument);
        try
        {
            _process = Process.Start(start)!;
        }
        catch (Win32Exception e)
        {
            throw new DeviceHostException(DeviceHostException.HostMissing, help, inner: e);
        }

        ProcessId = _process.Id;
        // 標準エラーは診断用で、識別子を含むことがある。詰まらないよう読み、残さない。
        _ = DiscardAsync(_process.StandardError.BaseStream);
        _client = new DeviceHostClient(_process.StandardInput.BaseStream, _process.StandardOutput.BaseStream, time);
        _client.DevicesChanged += list => DevicesChanged?.Invoke(list);
        _client.Disconnected += (session, location) => Disconnected?.Invoke(session, location);
        _client.Exited += OnClientExited;
        _client.Start();
        return _client;
    }

    private void OnClientExited()
    {
        Kill();
        Exited?.Invoke();
    }

    private void Kill()
    {
        try
        {
            if (_process is { HasExited: false })
            {
                WasKilled = true;
                _process.Kill(entireProcessTree: true);
            }
        }
        catch (Exception e) when (e is InvalidOperationException or Win32Exception or AggregateException)
        {
            // すでに終了している。
        }
    }

    private static async Task DiscardAsync(Stream stream)
    {
        try
        {
            await stream.CopyToAsync(Stream.Null).ConfigureAwait(false);
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException)
        {
            // 子プロセスの終了。
        }
    }
}
