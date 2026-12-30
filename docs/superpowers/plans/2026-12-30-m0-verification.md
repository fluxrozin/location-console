# M0 技術検証 実装計画

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** USB 接続の iPhone で位置の設定・維持・変更・解除が成立するかを実測し、OSM の利用条件を満たす地図の一点選択を動かす。

**Architecture:** Python 側は、USB 限定の端末選択とセッション管理を部品として作り、確認つきのプローブから使う。.NET 側は、座標変換と HTTP キャッシュを単体テストで固め、最小の WPF 画面で地図をつなぐ。両者をつなぐ IPC は M1 で作る。M0 の部品は M1 でもそのまま使う。

**Tech Stack:** Python 3.12 x64、uv、pymobiledevice3 11.84.0、pytest、.NET 10（SDK 11.0.100）、WPF、Mapsui.Wpf 5.3.0、xUnit v3

**Spec:** `docs/superpowers/specs/2026-12-30-location-console-design.md`

## Global Constraints

- **コミット、プッシュ、公開をしない。** 各タスクの終わりは、コミットの代わりに `git status --short` で変更範囲を確認する。
- 実機へ座標を送るのは、対象端末と地点を示してユーザーの許可を得た Task 6 だけ。自動テストは実機に触れない。
- iOS 17.4 以降、USB 接続のみ。`PreferredRsdTunnel` は使わない。
- イベントループを止めない。キー入力は `asyncio.to_thread(input, …)` で待つ。
- 解除の結果は「送信した」とだけ表示する。「解除済み」「解除成功」と書かない。
- 自動テストから `tile.openstreetmap.org` にアクセスしない。
- 記録とログに、座標、UDID、端末名を残さない。
- User-Agent は `LocationConsole/0.1.0`。Referer と `no-cache` は送らない。
- パッケージの版は固定する。`uv.lock` と NuGet の `packages.lock.json` を残す。

## Review Focus

1. 同じ iPhone が USB と Wi-Fi の両方で一覧に出る → 1 台と数え、USB 側を使う（Task 1）
2. 設定中に Ctrl+C や例外で中断する → 解除を試みてから終わる（Task 2・3）
3. 設定中に USB を抜く → 固まらず「状態不明」と報告する（Task 2）
4. 公衆 Wi-Fi のログイン画面などが、タイルの代わりに HTML を 200 で返す → キャッシュに残さない（Task 5）
5. 書き込み中の強制終了でキャッシュが壊れる → 例外にせず取り直す（Task 5）

## File Structure

```text
.gitignore  global.json  Directory.Build.props  Directory.Packages.props  LocationConsole.sln
device-host/
  pyproject.toml  .python-version  uv.lock
  src/location_console_host/errors.py    エラーコードと例外の対応
  src/location_console_host/devices.py   USB 端末の一覧、iOS 版の判定
  src/location_console_host/session.py   トンネルと DVT の寿命、set / clear
  src/location_console_host/probe.py     M0 用の対話プローブ
  tests/
src/LocationConsole.Core/GeoCoordinate.cs
src/LocationConsole/Map/{MapProjection,TileProvider,TileCacheHandler,TileLayerFactory}.cs
src/LocationConsole/{App,MainWindow}.xaml
tests/LocationConsole.Tests/
docs/verification/m0.md                  検証手順と結果
```

---

### Task 1: Python 環境と USB 端末の選択

**Files:** Create `.gitignore`、`device-host/pyproject.toml`、`.python-version`、`errors.py`、`devices.py`。Test `device-host/tests/test_devices.py`

**Interfaces:**

- Produces（`errors.py`）: `class HostError(Exception)`。属性は `code: str`、`message: str`、`retryable: bool`
- Produces（`devices.py`）:
  - `@dataclass(frozen=True) class UsbDevice: udid: str`
  - `def usb_only(devices: Iterable[MuxDevice]) -> list[UsbDevice]`
  - `async def list_usb_devices() -> list[UsbDevice]`
  - `def require_single(devices: list[UsbDevice]) -> UsbDevice`
  - `def require_supported_ios(version: str) -> None`

- [ ] **Step 1: プロジェクトを作る**

`.python-version` は `cpython-3.12-windows-x86_64`。`pyproject.toml` で決める値:

```toml
[project]
name = "location-console-host"
version = "0.1.0"
requires-python = ">=3.12,<3.13"
dependencies = ["pymobiledevice3==11.84.0"]

[dependency-groups]
dev = ["pytest==9.2.0", "pytest-asyncio==1.5.0"]

[tool.uv]
python-preference = "only-managed"

[tool.pytest.ini_options]
asyncio_mode = "auto"
testpaths = ["tests"]
```

ビルドバックエンドは `uv_build`。`.gitignore` には `.venv/`、`__pycache__/`、`bin/`、`obj/`、`.vs/`、`*.user`、`TestResults/` を入れる。

- [ ] **Step 2: 環境を確認する**

Run（`device-host` で）: `uv sync` のあと `uv run python -c "import sys,struct,pymobiledevice3; print(sys.version, struct.calcsize('P')*8, sys.base_prefix)"`

Expected: 3.12 系、`64`、`base_prefix` が `AppData\Roaming\uv\python` の下

- [ ] **Step 3: 失敗するテストを書く**

`mux(serial, kind)` は `types.SimpleNamespace(serial=…, connection_type=kind, is_usb=kind == "USB")` を返す補助関数。

```python
def test_same_phone_on_usb_and_wifi_counts_once():
    assert usb_only([mux("A-1", "Network"), mux("A-1", "USB")]) == [UsbDevice("A-1")]

def test_wifi_only_phone_is_ignored():
    assert usb_only([mux("A-1", "Network")]) == []

def test_udid_with_and_without_dash_is_one_device():
    assert len(usb_only([mux("A-1", "USB"), mux("A1", "USB")])) == 1

@pytest.mark.parametrize("count,code", [(0, "DEVICE_DISCONNECTED"), (2, "DEVICE_AMBIGUOUS")])
def test_requires_exactly_one_device(count, code):
    with pytest.raises(HostError) as e:
        require_single([UsbDevice(str(i)) for i in range(count)])
    assert e.value.code == code

@pytest.mark.parametrize("version", ["17.4", "17.10", "18.0", "27.2"])
def test_supported_ios(version):
    require_supported_ios(version)

@pytest.mark.parametrize("version", ["16.7", "17.0", "17.3.1"])
def test_unsupported_ios(version):
    with pytest.raises(HostError) as e:
        require_supported_ios(version)
    assert e.value.code == "UNSUPPORTED_IOS"
```

- [ ] **Step 4: 失敗を確認する** — `uv run pytest tests/test_devices.py`。Expected: import エラーで FAIL
- [ ] **Step 5: `errors.py` と `devices.py` を実装する** — 版の比較は `packaging.version.Version`。一覧は `pymobiledevice3.usbmux.list_devices()`
- [ ] **Step 6: 成功を確認する** — 同じコマンドで全件 PASS
- [ ] **Step 7: 変更範囲を確認する** — `git status --short`

---

### Task 2: 端末セッション

**Files:** Create `session.py`、Modify `errors.py`。Test `tests/test_session.py`、`tests/test_errors.py`

**Interfaces:**

- Consumes: `UsbDevice`、`HostError`、`require_supported_ios`
- Produces（`errors.py`）: `def to_host_error(exc: BaseException) -> HostError`
- Produces（`session.py`）:
  - `@dataclass(frozen=True) class DeviceInfo: product_type: str; ios_version: str; developer_mode: bool`
  - `class SessionState(StrEnum)`: `IDLE`、`SET`、`CLEAR_SENT`、`UNKNOWN`
  - `class Backend(Protocol)`: `async read_info(udid: str, pair: bool) -> DeviceInfo`（lockdown だけを使い、読んだら閉じる）、`async open_tunnel(udid: str, pair: bool) -> DeviceInfo`、`async open_dvt() -> None`、`async set(lat: float, lon: float) -> None`、`async clear() -> None`、`async close_dvt() -> None`、`async close_tunnel() -> None`、`async wait_disconnected() -> None`
  - `class DeviceSession(backend: Backend, *, set_timeout: float = 10, clear_timeout: float = 5)`。属性 `state`。メソッドは `async open(udid, pair=False) -> DeviceInfo`、`async set(lat, lon) -> None`、`async clear(close_dvt: bool = True) -> None`、`async drop_dvt() -> None`（解除せずに DVT だけ閉じる。M0 の実測用）、`async close() -> None`
  - `class PmdBackend(Backend)`: pymobiledevice3 による実装

- [ ] **Step 1: 失敗するテストを書く**

`FakeBackend` は呼び出しを `calls: list[str]` に記録する。`set_error`、`clear_error`、`set_delay` を指定でき、`disconnect()` で `wait_disconnected()` を完了させる。

| テスト名 | 確認する内容 |
|---|---|
| `test_open_sends_no_location` | `calls == ["open_tunnel", "open_dvt"]`、`state == IDLE` |
| `test_clear_closes_dvt_after_sending` | 末尾が `["clear", "close_dvt"]`、`state == CLEAR_SENT` |
| `test_clear_can_leave_dvt_open` | `clear(close_dvt=False)` で `close_dvt` を呼ばない |
| `test_set_after_clear_reopens_dvt` | 2 回目の `set` の直前に `open_dvt` |
| `test_set_timeout_is_unknown_and_tears_down` | `set_timeout=0.05` で `TIMEOUT`、`state == UNKNOWN`、`close_dvt` と `close_tunnel` を呼び、`set` は 1 回だけ |
| `test_disconnect_after_set_is_unknown` | `disconnect()` 後、1 秒以内に `state == UNKNOWN` |
| `test_set_after_disconnect_is_rejected` | `DEVICE_DISCONNECTED`。`backend.set` は増えない |
| `test_failed_clear_is_not_clear_sent` | `clear_error` で例外、`state == UNKNOWN` |
| `test_close_clears_when_location_may_remain` | `SET` から `close()` すると `clear` が `close_tunnel` より前 |
| `test_clear_reopens_dvt_when_closed` | `drop_dvt()` の後は `UNKNOWN`。続く `clear` は `open_dvt`、`clear` の順 |
| `test_cancel_during_set_is_unknown` | `set` の応答待ちを取り消すと `UNKNOWN`。続く `close()` で `clear` を呼ぶ |
| `test_close_without_set_sends_nothing` | `clear` を呼ばない |
| `test_rejected_set_keeps_previous_state` | `set_error=HostError("DEVICE_REJECTED", …)` で直前の状態のまま |

`test_errors.py` は次の対応を確認する。

| 例外（`pymobiledevice3.exceptions`） | コード |
|---|---|
| `NotPairedError`、`NotTrustedError`、`PairingDialogResponsePendingError`、`UserDeniedPairingError`、`InvalidHostIDError` | `NOT_TRUSTED` |
| `PasswordRequiredError` | `DEVICE_LOCKED` |
| `DeveloperModeIsNotEnabledError` | `DEVELOPER_MODE_OFF` |
| `UserspaceTunnelUnavailableError` | `UNSUPPORTED_IOS` |
| `NoDeviceConnectedError`、`DeviceNotFoundError`、`ConnectionTerminatedError`、`ConnectionError`（標準） | `DEVICE_DISCONNECTED` |
| `TimeoutError`（標準） | `TIMEOUT` |
| `HostError` | そのまま返す |
| その他 | `INTERNAL` |

`PasswordRequiredError` は `PairingError` の派生なので、先に判定する。例外の生成に引数が必要なものは `Cls.__new__(Cls)` で作る。

- [ ] **Step 2: 失敗を確認する** — `uv run pytest tests/test_session.py tests/test_errors.py`。Expected: FAIL
- [ ] **Step 3: `to_host_error` と `DeviceSession` を実装する** — 操作は `asyncio.Lock` で直列化。`open` の後に `wait_disconnected()` を監視するタスクを 1 つ動かし、`close` で取り消す
- [ ] **Step 4: 成功を確認する** — 同じコマンドで全件 PASS
- [ ] **Step 5: `PmdBackend` を実装する**

USB 限定を守るための接続順は次のとおり。トンネルが lockdown の所有者になり、閉じるときに一緒に閉じる。

```python
lockdown = await create_using_usbmux(
    serial=udid, connection_type="USB", autopair=pair, pair_timeout=80 if pair else None
)
# 未信頼、iOS 17.4 未満、開発者モード無効なら、lockdown を閉じて HostError

async def provider() -> TunnelProvider:
    return TunnelProvider(await CoreDeviceTunnelProxy.create(lockdown), lockdown)

self._tunnel = UserspaceRsdTunnel(provider_factory=provider)
self._rsd = await self._tunnel.aopen()
```

- `read_info` は版と開発者モードで拒否せず、値をそのまま返す。拒否するのは `open_tunnel`。
- 信頼の有無は `lockdown.paired`、開発者モードは `await lockdown.get_developer_mode_status()` で調べる。
- `aopen()` が失敗したときも lockdown を閉じる。
- `open_dvt` は `DvtProvider(rsd).connect()` のあと `LocationSimulation(dvt).connect()`。`close_dvt` は `DvtProvider.close()`。
- `wait_disconnected` は、`tunnel.rsd is None` になるまで 0.5 秒間隔で確認する（切断時はライブラリがトンネルを閉じる）。

- [ ] **Step 6: import と全テストを確認する** — `uv run python -c "from location_console_host.session import PmdBackend"` と `uv run pytest`。Expected: エラーなし、全件 PASS
- [ ] **Step 7: 変更範囲を確認する** — `git status --short`

---

### Task 3: M0 プローブ

**Files:** Create `probe.py`、`docs/verification/m0.md`。Test `tests/test_probe.py`

**Interfaces:**

- Consumes: `DeviceSession`（`drop_dvt` を含む）、`PmdBackend`（`info` は `read_info` を直接使う）、`list_usb_devices`、`require_single`
- Produces: `python -m location_console_host.probe <command>`、および `async def run(command: str, session: DeviceSession, ask: Callable[[str], Awaitable[str]], a: tuple[float, float], b: tuple[float, float], hold_seconds: float) -> dict`

| コマンド | 動作 | 設計書 8 章 |
|---|---|---|
| `info` | `read_info` で機種、iOS、開発者モードを表示。未信頼なら `NOT_TRUSTED`。`--pair` のときだけ信頼を要求 | 1 |
| `connect` | DVT まで接続して閉じる | 2 |
| `hold` | A → 維持（既定 600 秒）→ B → 解除 | 3 |
| `clear-only` | A → `clear(close_dvt=False)` → 目視 → 閉じる | 4 |
| `close-only` | A → `drop_dvt()` → 目視 → 解除 | 5 |
| `unplug` | A → USB を抜いてもらう → 状態を表示 | 6 |
| `kill` | A → 目視 → `os._exit(1)` | 7 |
| `recover` | 再接続して解除だけを送る | 8 |

- 座標は `--a LAT LON` と `--b LAT LON`。既定値は設けず、送信するコマンドでは必須にする。
- 送信の直前に毎回「機種、iOS、送る座標」を表示し、`y` の入力を求める。それ以外は中止。
- 目視の結果は `y`（反映・復帰した）、`n`（しない）、`?`（分からない）で聞く。
- 最後に、コマンド、経過秒数、機種、iOS、状態、目視結果、エラーコードだけを JSON で 1 行表示する。

- [ ] **Step 1: 失敗するテストを書く**

`FakeBackend` と、答えを順に返す `ask` を使う。

| テスト名 | 確認する内容 |
|---|---|
| `test_declining_sends_nothing` | 答え `""` で `set` は 0 回、結果は `"aborted"` |
| `test_hold_order` | `hold_seconds=0` で `set(A)`、`set(B)`、`clear` の順 |
| `test_interrupt_during_hold_clears` | 維持中にタスクを取り消すと、`clear` を呼んでから終わる |
| `test_error_during_b_clears` | B の設定が失敗しても `clear` を呼ぶ |
| `test_result_has_no_private_data` | JSON に座標、UDID、端末名を含まない |
| `test_connect_sends_nothing` | `set` も `clear` も 0 回 |

- [ ] **Step 2: 失敗を確認する** — `uv run pytest tests/test_probe.py`。Expected: FAIL
- [ ] **Step 3: `probe.py` を実装する** — 起動は `asyncio.run(main(), loop_factory=asyncio.SelectorEventLoop)`。解除は `finally` で `session.close()` に任せる（`kill` を除く）
- [ ] **Step 4: 成功を確認する** — `uv run pytest`。Expected: 全件 PASS
- [ ] **Step 5: `docs/verification/m0.md` を作る** — 設計書 8 章の手順 1〜8 について、コマンド、目視する点、結果欄（合格／不合格／未実施）、観察欄を並べる。冒頭に復旧手順を書く: ①`recover` を実行、②ケーブルを抜いて地図を確認、③戻らなければ iPhone を再起動
- [ ] **Step 6: 端末なしの動作を確認する** — `uv run python -m location_console_host.probe info`。Expected: iPhone がなければ `DEVICE_DISCONNECTED` を表示して終了コード 1。トレースバックは出ない
- [ ] **Step 7: 変更範囲を確認する** — `git status --short`

---

### Task 4: .NET ソリューション、座標、投影

**Files:** Create `global.json`、`Directory.Build.props`、`Directory.Packages.props`、`LocationConsole.sln`、3 プロジェクト、`GeoCoordinate.cs`、`MapProjection.cs`。Test `GeoCoordinateTests.cs`、`MapProjectionTests.cs`

**Interfaces:**

- Produces（`LocationConsole.Core`）: `readonly record struct GeoCoordinate`。`double Latitude`、`double Longitude`、`static bool TryCreate(double latitude, double longitude, out GeoCoordinate value)`、`bool IsDisplayable`、`const double MaxDisplayLatitude = 85.051129`
- Produces（`LocationConsole.Map`）: `static class MapProjection`。`MPoint ToMap(GeoCoordinate c)`、`bool TryToGeo(MPoint p, out GeoCoordinate c)`

- [ ] **Step 1: ソリューションを作る**

- `dotnet new sln --name LocationConsole --format sln`
- `global.json`: SDK `11.0.100`、`rollForward: latestFeature`
- `Directory.Build.props`: `Nullable` と `ImplicitUsings` を有効、`TreatWarningsAsErrors` と `RestorePackagesWithLockFile` を `true`、`Version` を `0.1.0`
- 対象: Core は `net10.0`、アプリとテストは `net10.0-windows`
- 版: Mapsui.Wpf 5.3.0、xunit.v3 4.0.4、xunit.runner.visualstudio 4.0.2、Microsoft.NET.Test.Sdk 18.13.0、Microsoft.Extensions.TimeProvider.Testing 11.1.0

CommunityToolkit.Mvvm は M1 で追加する。

- [ ] **Step 2: 失敗するテストを書く**

```csharp
[Theory]
[InlineData(35.681236, 139.767125)]
[InlineData(-33.8568, 151.2153)]
[InlineData(40.690008, -74.045843)]
[InlineData(-22.9519, -43.2105)]
[InlineData(0, 0)]
public void RoundTrip(double lat, double lon)
{
    Assert.True(GeoCoordinate.TryCreate(lat, lon, out var c));
    Assert.True(MapProjection.TryToGeo(MapProjection.ToMap(c), out var back));
    Assert.Equal(lat, back.Latitude, 1e-6);
    Assert.Equal(lon, back.Longitude, 1e-6);
}

[Fact]
public void MapXIsLongitude()
{
    GeoCoordinate.TryCreate(0, 90, out var c);
    var p = MapProjection.ToMap(c);
    Assert.Equal(10018754.17, p.X, 0.01);
    Assert.Equal(0, p.Y, 0.01);
}
```

- `TryCreate` が拒否する値: 緯度 ±90.0001、経度 ±180.0001、NaN、±Infinity。`139.767125, 35.681236`（緯度と経度の逆転）も範囲外として拒否する
- `TryCreate` が受け付ける値: 緯度 ±90、経度 ±180
- `IsDisplayable`: 85.05 は真、85.06 は偽
- 日付変更線: 経度 190 度に当たる X（21150703.25）は −170 度になる（誤差 1e-6 以内）

- [ ] **Step 3: 失敗を確認する** — `dotnet test LocationConsole.sln`。Expected: コンパイルエラー
- [ ] **Step 4: 両型を実装する** — 変換は `SphericalMercator.FromLonLat(lon, lat)` と `ToLonLat(x, y)`
- [ ] **Step 5: 成功を確認する** — `dotnet test LocationConsole.sln`。Expected: 全件 PASS、警告 0
- [ ] **Step 6: 変更範囲を確認する** — `git status --short`

---

### Task 5: タイルキャッシュと最小の地図画面

**Files:** Create `TileProvider.cs`、`TileCacheHandler.cs`、`TileLayerFactory.cs`、`MainWindow.xaml(.cs)`。Test `TileCacheHandlerTests.cs`、`TileLayerFactoryTests.cs`

**Interfaces:**

- Consumes: `GeoCoordinate`、`MapProjection`
- Produces:
  - `record TileProvider(string UrlTemplate, string AttributionText, string AttributionUrl, int MaxZoom)`。`static TileProvider OpenStreetMap` は最大ズーム 19
  - `sealed class TileCacheHandler(string directory, long maxBytes, TimeProvider time, HttpMessageHandler inner) : DelegatingHandler`。`DateTimeOffset? BlockedUntil`、`void ResetBlock()`、`event EventHandler? BlockedChanged`
  - `static class TileLayerFactory`。`TileLayer Create(TileProvider provider, HttpClient client)`

- [ ] **Step 1: 失敗するテストを書く**

内側に、要求を記録して用意した応答を返す偽の `HttpMessageHandler` を置き、時刻は `FakeTimeProvider` で進める。保存先はテストごとの一時フォルダー。

| テスト名 | 確認する内容 |
|---|---|
| `FreshTile_IsServedFromDisk` | `max-age=3600`。2 回目は要求なし。別インスタンスでも要求なし |
| `ExpiresHeader_IsHonoured` | `Cache-Control` がなければ `Expires` に従う |
| `NoCacheHeaders_KeepsSevenDays` | 6 日 23 時間は要求なし、7 日 1 分で再取得 |
| `ExpiredTile_IsRevalidated` | `If-None-Match` と `If-Modified-Since` を送る。304 なら元の画像を 200 で返し、期限を更新 |
| `NoStore_IsNotSaved` | 保存せず、毎回要求する |
| `ConcurrentRequests_AreMerged` | 同じ URL の同時 5 件で要求 1 回。1 件を取り消しても残り 4 件は成功 |
| `TooManyRequests_StopsAllRequests` | 429 の後、別の URL も送らない。`Retry-After: 120` なら 120 秒後に再開 |
| `Forbidden_BlocksFiveMinutes` | 403 で `Retry-After` なし → 5 分間停止。`ResetBlock()` で即再開 |
| `BlockedOrOffline_ServesStaleTile` | 停止中と通信例外のとき、期限切れの画像を返す |
| `HtmlResponse_IsNotCached` | 200 でも `text/html` なら保存せず、502 を返す |
| `CorruptCacheFile_IsRefetched` | 画像を途中で切り詰める、またはメタデータを壊す → 例外なしで再取得 |
| `OverLimit_RemovesOldestFirst` | 上限を超えたら、最後に使った時刻が古いものから消す |

`TileLayerFactoryTests` は次を確認する。

- `Create` した層の `Attribution.Text` が `© OpenStreetMap contributors`
- 層の `TileSource` からタイル 1 枚を取得すると、要求の User-Agent が `LocationConsole/0.1.0`、Referer と `Cache-Control` がない

- [ ] **Step 2: 失敗を確認する** — `dotnet test LocationConsole.sln`。Expected: FAIL
- [ ] **Step 3: `TileCacheHandler` を実装する**

- ファイル名は URL の SHA-256。画像 `.tile` とメタデータ `.json`（期限、ETag、Last-Modified、画像の長さとハッシュ）を、一時ファイルに書いてから置き換える
- 共有の取得は呼び出し元の取り消しから切り離し、各呼び出し元は `WaitAsync(cancellationToken)` で待つ
- 停止中で保存済みの画像がなければ、通信せずに 503 を返す
- 内側へ送る要求は HTTP/2、`RequestVersionOrLower`

- [ ] **Step 4: `TileLayerFactory` を実装する** — `HttpTileSource` に `GlobalSphericalMercator(0, MaxZoom)`、`configureHttpRequestMessage` で User-Agent を設定。`TileLayer` には `dataFetchStrategy: new MinimalDataFetchStrategy()` と `httpClient: client` を渡す
- [ ] **Step 5: 成功を確認する** — `dotnet test LocationConsole.sln`。Expected: 全件 PASS
- [ ] **Step 6: 最小の画面を作る**

- 地図、赤い候補ピン 1 個、下部に緯度・経度（小数 6 桁）、右下に出典リンク。端末の操作は置かない
- 選択は `MapControl.MapTapped` の `WorldPosition` を `TryToGeo` に渡す。`GestureType` は単独タップだけを扱う
- 右下の出典は WPF のリンクで表示し、既定のブラウザーで開く
- `App.xaml` に `ThemeMode="System"`。初期表示は東京駅付近、ズーム 14 程度
- 停止中は、理由と再試行ボタンを地図の上部に出す

- [ ] **Step 7: 画面を動かして確認する** — `dotnet run --project src/LocationConsole`

公式タイルを、人が見る範囲だけ表示する。確認する点:

- クリックでピンが置かれ、既知の地点（東京駅）で座標がおおむね合う
- ドラッグで地図を動かしてもピンは動かない。ホイールはポインター周辺を拡大する
- 再起動して同じ範囲を表示すると、キャッシュから出る（`tiles` フォルダーのファイル数が増えない）
- 実際に送られた User-Agent（テストで確認済みの値）でタイルが拒否されない

- [ ] **Step 8: 結果を `docs/verification/m0.md` に記録し、`git status --short` を確認する**

---

### Task 6: 実機での検証（ユーザー立ち会い）

**Files:** Modify `docs/verification/m0.md`、`docs/superpowers/specs/2026-12-30-location-console-design.md`

**Interfaces:** Consumes: Task 3 のプローブ

**開始条件:** iPhone が USB で接続され、ロックが解除されていること。

- [ ] **Step 1: `probe info` を実行する** — 未信頼なら、ユーザーに確認してから `--pair` を付ける。17.4 未満ならここで止めて報告する
- [ ] **Step 2: `probe connect` を実行する** — Expected: 状態 `IDLE`、座標の送信なし
- [ ] **Step 3: 送信の許可を得る** — 対象の機種・iOS と地点 A・B を示し、チャットで許可を求める。許可がなければここで止める
- [ ] **Step 4: `hold` を実行する** — A の反映、10 分間の維持、B への変更、解除後の復帰を iPhone の地図で見てもらう
- [ ] **Step 5: `clear-only` を実行する** — `clear()` だけで戻るかを記録する
- [ ] **Step 6: `close-only`、`unplug`、`kill` を順に実行する** — `unplug` と `kill` の後は必ず `recover` を実行し、復帰を見てもらう
- [ ] **Step 7: 画面ロック中に `connect` と `recover` を試す** — 例外とエラーコードの対応を記録する
- [ ] **Step 8: 結果を反映する** — `m0.md` に機種、iOS、各手順の結果を書く。設計書 3 章の【要実測】と、エラーコードの対応を実測に合わせて直す
- [ ] **Step 9: M1 に進めるか判定する** — 設計書 8 章の手順 1〜4 がすべて合格なら M1 の計画へ。1 つでも不合格なら、原因と選択肢を報告する
