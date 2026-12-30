# DeviceHost の通信仕様（プロトコル 1）

アプリは `python -I -X utf8 -m location_console_host` を 1 個だけ起動し、標準入出力でやり取りする。

- 1 行 1 JSON、UTF-8（BOM なし）、改行は `\n`。標準出力は JSON 専用。標準エラーは診断用で、アプリは読み捨てる。
- 要求は `{"id": 整数, "method": 文字列, "params": オブジェクト}`。応答は同じ `id` と、`ok`、`result` または `error`。
- 端末への操作は届いた順に 1 つずつ行う。`hello` と `device.list` は待たない。
- UDID は出力しない。`deviceId` は起動中だけ有効な番号、`fingerprint` は `SHA-256(salt + ハイフンを除いた UDID)`。

## 要求

| メソッド | params | result |
|---|---|---|
| `hello`（最初に必須） | `protocol: 1`、`salt`（16 進 32 文字以上） | `protocol`、`host` |
| `device.list` | なし | `devices: [Device]` |
| `device.open` | `deviceId`、`pair`（既定 `false`。`true` のときだけ iPhone に信頼の確認を出す） | `sessionId`、`device` |
| `location.set` | `sessionId`、`latitude`、`longitude` | `sessionId`、`status: "set_acknowledged"` |
| `location.clear` | `sessionId` | `sessionId`、`status: "clear_sent"` |
| `device.close` | `sessionId` | `status: "closed"`、`location` |
| `shutdown` | なし | `status: "closed"`、`location`。応答後に終了する |

`Device` は `{deviceId, fingerprint, name, model, iosVersion}`。取得できない項目は `null`。

`clear_sent` は解除要求を送れたことだけを表す。端末は解除に応答を返さない。

## イベント

```jsonl
{"event":"device.listChanged","devices":[],"error":{"code":"USB_SERVICE_UNAVAILABLE","message":"…","retryable":true}}
{"event":"device.disconnected","sessionId":"s1","location":"unknown"}
```

- `device.listChanged` の `error` は、一覧を取得できないときだけ付く。接続を失った直後は、一覧が同じでももう一度送る。
- `device.disconnected` は、閉じる操作以外で接続を失ったとき、セッションごとに一度だけ送る。

## 状態とエラー

`location` は、iPhone に設定した位置について分かっていること。`idle`（何もしていない）、`set`、`clear_sent`、`unknown`（残っている可能性がある）。

```json
{"id":4,"ok":false,"error":{"code":"DEVICE_DISCONNECTED","message":"…","retryable":true,"location":"unknown"}}
```

`error.location` は失敗後の状態。その要求が今のセッションに属さなければ `null`。`retryable` は、原因を取り除けばもう一度試せるという意味で、自動再送の指示ではない。

| コード | 意味 |
|---|---|
| `NOT_TRUSTED` | iPhone がこの PC を信頼していない |
| `DEVICE_LOCKED` | ロックの解除が必要 |
| `DEVELOPER_MODE_OFF` | 開発者モードが無効 |
| `UNSUPPORTED_IOS` | iOS 17.4 未満 |
| `DEVICE_DISCONNECTED` | USB 接続がない、または切れた |
| `USB_SERVICE_UNAVAILABLE` | Apple Mobile Device Service に接続できない |
| `STALE_SESSION` | 古い `sessionId` |
| `INVALID_COORDINATE` | 座標が範囲外または数値でない。端末には送っていない |
| `TIMEOUT` | 時間内に応答がない |
| `DEVICE_REJECTED` | iPhone が拒否した |
| `BAD_REQUEST` | 要求の形式、順序、版が正しくない |
| `INTERNAL` | 上記以外 |

## 終了

標準入力が閉じるか `shutdown` を受けると、実行中の操作を打ち切り、位置が残っている可能性があれば解除を試み、最長 10 秒で終了する。
