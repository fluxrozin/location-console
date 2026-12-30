# Location Console

PC の地図で選んだ地点を、USB でつないだ自分の iPhone のテスト位置として設定し、解除する Windows アプリです。個人のデバッグ用で、API キー、課金登録、iPhone 側のアプリは要りません。

> **ケーブルを抜く前に、必ず「位置情報を解除」を押してください。** 設定したままケーブルを抜くと、設定した位置がしばらく残ります。検証では約 30 秒で戻りましたが、必ず戻るとは限りません。

状態: 初版の実装済み。iPhone18,2（iOS 27.3.1）で、設定、変更、解除、復旧を確認しました。ほかの機種と iOS は未確認です。詳しくは [docs/verification/m1.md](docs/verification/m1.md) にあります。

## 必要なもの

- Windows 11（x64）
- Apple Mobile Device Service（Microsoft Store の「Apple デバイス」アプリか iTunes に付属）
- iOS 17.4 以降の iPhone と、データ通信ができる USB ケーブル
- iPhone の「設定 → プライバシーとセキュリティ → デベロッパモード」をオンにしておくこと

管理者権限は要りません。

## インストール

`LocationConsole-Setup-<版>.exe` を実行します。.NET と Python は同梱しているので、別に入れる必要はありません。インストール後の容量は約 400 MB です。

- **警告が出たとき:** 署名を付けていないため、「Windows によって PC が保護されました」と出ることがあります。入手元がこのリポジトリであることを確かめてから、「詳細情報」→「実行」を選んでください。
- **更新:** アプリを閉じてから、新しい版のインストーラーを実行します。
- **削除:** Windows の「設定 → アプリ → インストールされているアプリ」から削除します。履歴やお気に入りなどのデータも消すか尋ねられます。**iPhone の位置をまだ解除していない場合は「いいえ」を選んでください。**

## ソースから起動する

次のものが必要です。

- [.NET SDK 11.0.100 以降の 11.0 系](https://dotnet.microsoft.com/download)と .NET 10 デスクトップ ランタイム
- [uv](https://docs.astral.sh/uv/)（Python 3.12 は uv が用意します）

リポジトリの最上位フォルダーで実行します。準備は初回だけです。

```powershell
uv sync --directory device-host
```

```powershell
dotnet run --project src/LocationConsole
```

## 使い方

1. iPhone を USB でつなぎ、ロックを解除します。1 台だけなら自動で接続します。2 台以上あるときは、右下で選んで「接続」を押します。
2. 未信頼と表示されたら「信頼を要求」を押し、iPhone の画面で「信頼」を選びます。
3. 地点を選びます。選んだだけでは iPhone に送りません。
   - 地図をクリックする。赤いピンはドラッグで動かせます。
   - 地名、施設名、住所を検索する。
   - 緯度と経度を入力して Enter を押す。「緯度, 経度」の貼り付けもできます。
   - 履歴かお気に入りから選ぶ（下の説明）。
4. 「この位置に設定」を押します。設定した地点に青い印が付きます。
5. 終わったら「位置情報を解除」を押し、**iPhone の地図で現在地に戻ったことを確認します。** アプリに分かるのは、解除要求を送れたことまでです。

位置を設定したまま閉じると、先に解除を試みます。解除できなければ「再試行」「未確認のまま終了」「終了をやめる」から選べます。

### 履歴とお気に入り

- **履歴:** 空の検索欄をクリックするか、↓ キーを押すと出ます。検索結果から選んだ地点が、新しい順に 20 件まで残ります。検索欄に直接入れた座標は残りません。
- **お気に入り:** 検索の横の ★ で開きます。「今の地点を登録」で、赤いピンの地点に名前を付けて登録できます。検索結果と履歴の ☆ でも登録でき、もう一度押すと外れます。
- **お気に入りを探す:** 検索欄に文字を打つと、名前か住所に合うお気に入りがすぐ下に出ます。ここまでは外部に送りません。「検索」か Enter を押すと検索語が送られ、合うお気に入りの下に検索結果が並びます。

どちらから選んでも、赤いピンが動くだけで iPhone には送りません。

## 位置が戻らないとき

1. iPhone をつなぎ直し、ロックを解除して、アプリで「位置情報を解除」を押します。前回の設定が残っている可能性があれば、起動時に警告が出ます。
2. 「通信プログラムが止まりました」と出ていたら「再起動」を押し、接続してから解除します。
3. それでも戻らなければ、iPhone を再起動します（再起動で戻ることは確認していません）。

座標を自動で送り直すことも、再接続時に自動で解除することもありません。

## 外部に送るもの

| 送り先 | 送るもの | いつ |
|---|---|---|
| OpenStreetMap（tile.openstreetmap.org） | 表示している範囲の地図タイルの番号 | 地図を表示したとき |
| Photon（photon.komoot.io） | 検索語 | 地名や施設名を検索したとき |
| 国土地理院（msearch.gsi.go.jp） | 検索語 | 番地付きの住所を検索したとき |

検索は、片方で見つからなければもう一方にも送ります。検索欄に入力した座標と、設定した座標は送りません。

どの送り先にも、アプリの名前と版、このリポジトリの URL を識別名（User-Agent）として送ります。

PC に保存するのは `%LOCALAPPDATA%\LocationConsole` の次の 3 つです。ログファイルは作りません。

- `tiles`: 地図のキャッシュ（上限 256 MB）。見た範囲が分かるので、気になる場合はアプリを閉じてから消してください。
- `recovery.json`: 解除を確認していない iPhone の記録。中身は照合用のハッシュと日時で、座標、端末名、UDID は含みません。警告が出なくなるため、解除前には消さないでください。壊れて読めなかったときは、`recovery.broken.json` に退避します。
- `places.json`: 履歴とお気に入り。**地点の名前と座標が入ります。** 履歴は「すべて消去」で消せます。壊れて読めなかったときは `places.broken.json` に退避します。こちらにも地点が残るので、不要なら消してください。

## 既知の制約

- USB 接続だけに対応し、同時に扱えるのは 1 台です。
- 緯度が ±85.051129 度を超える地点は、地図に表示できないため設定できません。
- 地図と検索には通信が必要です。どちらも公共のサービスで、常に使える保証はありません。
- 国土地理院の住所検索は、利用条件の明記を確認できていません。
- iPhone との通信に使う部品（pymobiledevice3）は Apple の公式ツールではなく、iOS の更新で動かなくなる可能性があります。
- 間接的に使う Pillow 13.0.0 に、Brotli 復号の脆弱性の指摘があります（2026-12-30 時点で修正版なし）。このアプリは画像の復号に Pillow を使わないため影響は小さいとみていますが、修正版が出たら更新してください。インストーラー版には Pillow を入れていません。

## 開発

```powershell
uv run --directory device-host pytest -q
```

```powershell
dotnet test --solution LocationConsole.sln
```

自動テストは実機にも、地図や検索の外部サービスにもつながりません。

iPhone なしで画面を試すには、Debug ビルドで模擬端末を使います。題名に「（模擬端末）」と出ます。

```powershell
$env:LOCATIONCONSOLE_FAKE_HOST = 'normal'; dotnet run --project src/LocationConsole; Remove-Item Env:LOCATIONCONSOLE_FAKE_HOST
```

`normal` のほかに `two-devices`、`untrusted`、`unplug-after-set`、`clear-fails`、`crash-on-set` などがあります（`device-host/tests/fake_host.py`）。

インストーラーは次のコマンドで作ります。[Inno Setup 7](https://jrsoftware.org/isinfo.php) と PowerShell 7 が必要です。`dist/` に、インストーラーと、対応するソースの ZIP ができます。

```powershell
pwsh packaging/build.ps1
```

**配布するときは、必ず 2 つを同じ場所に置いてください。** GPL の部品を同梱しているため、ソースも提供する必要があります。

| 文書 | 内容 |
|---|---|
| [設計書](docs/superpowers/specs/2026-12-30-location-console-design.md) | 方式、状態、時間切れ、復旧の考え方 |
| [通信の仕様](docs/ipc.md) | アプリと DeviceHost の間の JSON Lines |
| [インストーラーの設計書](docs/superpowers/specs/2026-12-31-installer-design.md) | 同梱するもの、導入と削除の動作、ライセンス |
| [M0 の検証記録](docs/verification/m0.md) | コマンドによる実機の検証 |
| [M1 の検証記録](docs/verification/m1.md) | T01〜T11 の結果 |

## 出典とライセンス

- 地図と Photon の検索結果: © OpenStreetMap contributors（ODbL）
- 住所の検索結果: 国土地理院
- 主な依存: pymobiledevice3（GPL-3.0-or-later）、Mapsui（MIT）、CommunityToolkit.Mvvm（MIT）

このリポジトリのコードは [MIT License](LICENSE) です。ただし `device-host/` は、GPL の pymobiledevice3 を直接使うため [GPL-3.0-or-later](device-host/LICENSE) とします。2 つは別のプロセスで動き、標準入出力の JSON でやり取りします。

インストーラーに同梱した部品のライセンス文は、インストール先の `licenses` フォルダーにあります。
