using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace LocationConsole.Map;

/// <summary>
/// 地図タイルのディスクキャッシュ。配信元のキャッシュ指示に従い、拒否されたら要求を止める。
/// </summary>
/// <remarks>
/// 1 タイルを 1 ファイルに保存する（1 行目が JSON の情報、以降が画像）。ファイルの更新日時は最後に使った時刻。
/// </remarks>
public sealed class TileCacheHandler : DelegatingHandler
{
    private static readonly TimeSpan DefaultLifetime = TimeSpan.FromDays(7);
    private static readonly TimeSpan DefaultBlock = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan FetchTimeout = TimeSpan.FromSeconds(30);

    private readonly string _directory;
    private readonly long _maxBytes;
    private readonly TimeProvider _time;
    private readonly ConcurrentDictionary<string, Lazy<Task<Tile>>> _inFlight = new();
    private readonly Lock _diskLock = new();
    private readonly Lock _blockLock = new();
    private long _totalBytes;
    private DateTimeOffset? _blockedUntil;

    public TileCacheHandler(string directory, long maxBytes, TimeProvider time, HttpMessageHandler inner)
        : base(inner)
    {
        (_directory, _maxBytes, _time) = (directory, maxBytes, time);
        try
        {
            Directory.CreateDirectory(directory);
            foreach (var file in new DirectoryInfo(directory).GetFiles())
            {
                if (file.Extension == ".tmp")
                    TryDelete(file); // 書き込み中に終了した残り
                else
                    _totalBytes += file.Length;
            }
        }
        catch (Exception e) when (IsDiskError(e))
        {
            // 保存できなくても地図は表示できる。
        }
    }

    /// <summary>配信元に拒否され、要求を止めている期限。止めていなければ null。</summary>
    public DateTimeOffset? BlockedUntil
    {
        get
        {
            lock (_blockLock)
                return _blockedUntil;
        }
    }

    /// <summary>停止と再開の通知。UI スレッド以外から呼ばれる。</summary>
    public event EventHandler? BlockedChanged;

    public void ResetBlock()
    {
        lock (_blockLock)
        {
            if (_blockedUntil is null)
                return;
            _blockedUntil = null;
        }

        BlockedChanged?.Invoke(this, EventArgs.Empty);
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var key = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(request.RequestUri!.AbsoluteUri)));
        var shared = Copy(request);
        // 取得は呼び出し元の取り消しから切り離す。1 件の取り消しで、待っている他の要求を失敗させない。
        var fetch = _inFlight.GetOrAdd(key, k => new Lazy<Task<Tile>>(() => Task.Run(() => FetchAndForgetAsync(k, shared))));
        var tile = await fetch.Value.WaitAsync(ct).ConfigureAwait(false);

        var response = new HttpResponseMessage(tile.Status) { RequestMessage = request };
        if (tile.Image is not null)
        {
            response.Content = new ByteArrayContent(tile.Image);
            response.Content.Headers.ContentType = new MediaTypeHeaderValue("image/png");
        }

        return response;
    }

    private async Task<Tile> FetchAndForgetAsync(string key, HttpRequestMessage request)
    {
        try
        {
            return await FetchAsync(key, request).ConfigureAwait(false);
        }
        finally
        {
            _inFlight.TryRemove(key, out _);
        }
    }

    private async Task<Tile> FetchAsync(string key, HttpRequestMessage request)
    {
        var cached = Read(key);
        if (cached is not null && _time.GetUtcNow() < cached.Meta.Expires)
            return Ok(cached.Image);
        if (IsBlocked())
            return Stale(cached) ?? new Tile(HttpStatusCode.ServiceUnavailable, null);

        if (cached?.Meta.ETag is { } etag)
            request.Headers.TryAddWithoutValidation("If-None-Match", etag);
        if (cached?.Meta.LastModified is { } modified)
            request.Headers.IfModifiedSince = modified;

        try
        {
            using var timeout = new CancellationTokenSource(FetchTimeout);
            using var response = await base.SendAsync(request, timeout.Token).ConfigureAwait(false);

            if (response.StatusCode == HttpStatusCode.NotModified && cached is not null)
            {
                Save(key, cached.Image, response, cached.Meta);
                return Ok(cached.Image);
            }

            if (response.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.Forbidden)
                BlockUntil(RetryAt(response));
            if (response.StatusCode != HttpStatusCode.OK)
                return Stale(cached) ?? new Tile(response.StatusCode, null);

            // ログイン画面などの HTML が 200 で返ることがある。画像以外は地図として扱わない。
            if (response.Content.Headers.ContentType?.MediaType?.StartsWith("image/", StringComparison.OrdinalIgnoreCase) != true)
                return Stale(cached) ?? new Tile(HttpStatusCode.BadGateway, null);

            var image = await response.Content.ReadAsByteArrayAsync(timeout.Token).ConfigureAwait(false);
            Save(key, image, response, previous: null);
            return Ok(image);
        }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException or IOException)
        {
            return Stale(cached) ?? throw new HttpRequestException("地図を取得できませんでした。", e);
        }
    }

    private static Tile Ok(byte[] image) => new(HttpStatusCode.OK, image);

    private static Tile? Stale(CachedTile? cached) => cached is null ? null : Ok(cached.Image);

    private static HttpRequestMessage Copy(HttpRequestMessage source)
    {
        var copy = new HttpRequestMessage(HttpMethod.Get, source.RequestUri)
        {
            Version = HttpVersion.Version20,
            VersionPolicy = HttpVersionPolicy.RequestVersionOrLower,
        };
        foreach (var header in source.Headers)
            copy.Headers.TryAddWithoutValidation(header.Key, header.Value);
        return copy;
    }

    private DateTimeOffset? ExpiryOf(HttpResponseMessage response)
    {
        var now = _time.GetUtcNow();
        var control = response.Headers.CacheControl;
        if (control?.NoStore == true)
            return null;
        if (control?.NoCache == true)
            return now;
        if (control?.MaxAge is { } maxAge)
            return now + maxAge - (response.Headers.Age ?? TimeSpan.Zero);
        if (response.Content.Headers.Expires is { } expires)
        {
            // PC の時計のずれを受けないよう、配信元の時刻との差で測る。"0" などの不正な値は遠い過去になる。
            var date = response.Headers.Date ?? now;
            return expires <= date ? now : now + (expires - date);
        }

        return now + DefaultLifetime;
    }

    private DateTimeOffset RetryAt(HttpResponseMessage response)
    {
        var now = _time.GetUtcNow();
        var retry = response.Headers.RetryAfter;
        var wait = retry?.Delta ?? (retry?.Date - now) ?? DefaultBlock;
        return now + (wait > TimeSpan.Zero ? wait : DefaultBlock);
    }

    private bool IsBlocked()
    {
        lock (_blockLock)
        {
            if (_blockedUntil is not { } until)
                return false;
            if (_time.GetUtcNow() < until)
                return true;
            _blockedUntil = null;
        }

        BlockedChanged?.Invoke(this, EventArgs.Empty);
        return false;
    }

    /// <summary>並行していた別の要求の拒否で、長い期限を縮めない。</summary>
    private void BlockUntil(DateTimeOffset until)
    {
        lock (_blockLock)
        {
            if (_blockedUntil >= until)
                return;
            _blockedUntil = until;
        }

        BlockedChanged?.Invoke(this, EventArgs.Empty);
    }

    private string PathOf(string key) => Path.Combine(_directory, key + ".tile");

    private CachedTile? Read(string key)
    {
        var path = PathOf(key);
        lock (_diskLock)
        {
            try
            {
                if (!File.Exists(path))
                    return null;
                var content = File.ReadAllBytes(path);
                var end = Array.IndexOf(content, (byte)'\n');
                if (end < 0)
                    return null;
                var meta = JsonSerializer.Deserialize<TileMeta>(content.AsSpan(0, end));
                var image = content[(end + 1)..];
                if (meta is null || meta.Sha256 != HashOf(image))
                    return null;
                File.SetLastWriteTimeUtc(path, _time.GetUtcNow().UtcDateTime);
                return new CachedTile(meta, image);
            }
            catch (Exception e) when (IsDiskError(e) || e is JsonException)
            {
                return null; // 壊れた保存は、ないものとして取り直す。
            }
        }
    }

    private void Save(string key, byte[] image, HttpResponseMessage response, TileMeta? previous)
    {
        if (ExpiryOf(response) is not { } expires)
            return;
        var meta = new TileMeta(
            expires,
            response.Headers.ETag?.ToString() ?? previous?.ETag,
            response.Content.Headers.LastModified ?? previous?.LastModified,
            HashOf(image));
        var path = PathOf(key);
        lock (_diskLock)
        {
            try
            {
                var temporary = $"{path}.{Guid.NewGuid():N}.tmp";
                byte[] content = [.. JsonSerializer.SerializeToUtf8Bytes(meta), (byte)'\n', .. image];
                File.WriteAllBytes(temporary, content);
                File.SetLastWriteTimeUtc(temporary, _time.GetUtcNow().UtcDateTime);
                var replaced = File.Exists(path) ? new FileInfo(path).Length : 0;
                File.Move(temporary, path, overwrite: true);
                _totalBytes += content.Length - replaced;
                if (_totalBytes > _maxBytes)
                    Trim();
            }
            catch (Exception e) when (IsDiskError(e))
            {
                // 保存に失敗しても、取得した画像は表示する。
            }
        }
    }

    /// <summary>使った時刻が古い順に消し、上限の 9 割まで減らす。</summary>
    private void Trim()
    {
        var files = new DirectoryInfo(_directory).GetFiles("*.tile").OrderBy(f => f.LastWriteTimeUtc).ToList();
        _totalBytes = files.Sum(f => f.Length);
        foreach (var file in files)
        {
            if (_totalBytes <= _maxBytes * 9 / 10)
                break;
            var length = file.Length;
            if (TryDelete(file))
                _totalBytes -= length;
        }
    }

    /// <summary>使用中などで消せないファイルは飛ばす。1 個のために他の整理を止めない。</summary>
    private static bool TryDelete(FileInfo file)
    {
        try
        {
            file.Delete();
            return true;
        }
        catch (Exception e) when (IsDiskError(e))
        {
            return false;
        }
    }

    private static string HashOf(byte[] image) => Convert.ToHexStringLower(SHA256.HashData(image));

    private static bool IsDiskError(Exception e) => e is IOException or UnauthorizedAccessException;

    private sealed record TileMeta(DateTimeOffset Expires, string? ETag, DateTimeOffset? LastModified, string Sha256);

    private sealed record CachedTile(TileMeta Meta, byte[] Image);

    private sealed record Tile(HttpStatusCode Status, byte[]? Image);
}
