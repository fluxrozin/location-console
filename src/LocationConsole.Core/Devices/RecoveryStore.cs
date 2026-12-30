using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace LocationConsole.Core.Devices;

/// <summary>
/// 解除を確認できていない端末の記録。異常終了の後、次の起動で警告するために使う。
/// </summary>
/// <remarks>座標、UDID、端末名は保存しない。</remarks>
public sealed class RecoveryStore
{
    private const int SaltBytes = 32;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly string _path;
    private readonly TimeProvider _time;
    private Dictionary<string, DateTimeOffset> _unresolved = [];
    private bool _readFailed; // 中身が残っているかもしれないファイルを、上書きしない

    private RecoveryStore(string path, TimeProvider time) =>
        (_path, _time, Salt) = (path, time, Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(SaltBytes)));

    /// <summary>端末を見分ける値を作るための、この PC だけの乱数。</summary>
    public string Salt { get; private set; }

    /// <summary>位置が残っている可能性がある端末。</summary>
    public IReadOnlyCollection<string> Unresolved => _unresolved.Keys;

    /// <summary>以前の記録を読めなかった。未解除の端末があったか分からない。確認するまで次の起動にも引き継ぐ。</summary>
    public bool WasUnreadable { get; private set; }

    public static RecoveryStore Load(string path, TimeProvider time)
    {
        var store = new RecoveryStore(path, time);
        try
        {
            if (File.Exists(path))
            {
                if (store.TryRead())
                    return store;
                store.WasUnreadable = true;
                File.Move(path, Path.ChangeExtension(path, ".broken.json"), overwrite: true);
            }

            store.Write(store._unresolved);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // 書けないままなら、位置を送る前の Mark で失敗として知らせる。
            store._readFailed = File.Exists(path);
            store.WasUnreadable |= store._readFailed;
        }

        return store;
    }

    /// <summary>読めなかった記録について、利用者が現在地を確かめた。</summary>
    public void AcknowledgeUnreadable()
    {
        WasUnreadable = false;
        TryWrite();
    }

    /// <summary>位置を送る前に呼ぶ。</summary>
    /// <exception cref="IOException">保存できない。位置を送ってはいけない。</exception>
    public void Mark(string fingerprint)
    {
        if (_readFailed)
            throw new IOException("以前の記録を読めないため、上書きしません。");
        if (_unresolved.ContainsKey(fingerprint))
            return;
        var next = new Dictionary<string, DateTimeOffset>(_unresolved) { [fingerprint] = _time.GetUtcNow() };
        try
        {
            Write(next);
        }
        catch (UnauthorizedAccessException e)
        {
            throw new IOException(e.Message, e);
        }

        _unresolved = next;
    }

    /// <summary>解除要求を送れた端末を外す。保存に失敗しても、次の起動で余分に警告するだけなので続ける。</summary>
    public void Resolve(string fingerprint)
    {
        if (_unresolved.Remove(fingerprint))
            TryWrite();
    }

    private void TryWrite()
    {
        if (_readFailed)
            return;
        try
        {
            Write(_unresolved);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
    }

    private bool TryRead()
    {
        try
        {
            var content = JsonSerializer.Deserialize<Content>(AtomicFile.Read(_path), Json);
            if (content is not { Salt: { } salt, Unresolved: { } entries } || Convert.FromHexString(salt).Length != SaltBytes)
                return false;
            _unresolved = entries.ToDictionary(e => e.Fingerprint, e => e.Since);
            Salt = salt;
            WasUnreadable = content.EarlierUnreadable == true;
            return true;
        }
        catch (Exception e) when (e is JsonException or FormatException or ArgumentException or NullReferenceException)
        {
            return false;
        }
    }

    private void Write(Dictionary<string, DateTimeOffset> unresolved)
    {
        var entries = unresolved.Select(e => new Entry(e.Key, e.Value)).ToList();
        var content = new Content(Salt, entries, WasUnreadable ? true : null);
        AtomicFile.Write(_path, file => JsonSerializer.Serialize(file, content, Json));
    }

    private sealed record Content(string? Salt, List<Entry>? Unresolved, bool? EarlierUnreadable);

    private sealed record Entry(string Fingerprint, DateTimeOffset Since);
}
