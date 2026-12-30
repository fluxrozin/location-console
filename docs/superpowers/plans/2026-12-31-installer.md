# インストーラー Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:executing-plans to implement this plan task-by-task.

**Goal:** 開発環境のない Windows 11 x64 で使える `LocationConsole-Setup-<版>.exe` を、スクリプト 1 本で作る。

**Architecture:** .NET は自己完結型で発行する。uv 管理の CPython 3.12 をコピーし、`uv.lock` の依存を `--target` で入れて `device-host/python` に置く。Inno Setup で利用者単位のインストーラーにまとめる。

**Tech Stack:** .NET 10（SDK 11）、uv、CPython 3.12、Inno Setup 7、PowerShell 7

**Spec:** [2026-12-31-installer-design.md](../specs/2026-12-31-installer-design.md)

## Global Constraints

- C# 側は MIT、`device-host/` は GPL-3.0-or-later
- 版は `Directory.Build.props` の `Version` だけで決める
- 管理者権限を求めない。アプリを強制終了しない。`%LOCALAPPDATA%\LocationConsole` を黙って消さない
- uv の共有 Python を変更しない（必ず `--target` を使う）
- 配布物に、作成した PC のユーザー名やパスを残さない
- コミット、プッシュ、公開は、明示的な指示があるまで行わない

## 調べて分かったこと

- `.venv` の中で `uv python find` を使うと `.venv` の Python が返る。元の Python は `sys.base_prefix` で調べる。
- `symbolicator-server` は公開元で MIT と確認。`wintun.dll` は、API だけを使うソフトと一緒なら再配布できる。
- Pillow は `pymobiledevice3` の画面配信用の機能だけが使う。修正版のない脆弱性があるため、同梱から外す。`av` も同じ機能だけが使い、GPL の x264 と x265 を含むバイナリのソースを用意できないため外す。
- Store 版の「Apple デバイス」はサービスを登録しない。サービスとパッケージの両方で判定する。

## Review Focus

- 起動中の上書きと削除: 先に閉じるよう求め、強制終了しない
- 無人の削除: データを残す
- 利用者の PC に別の Python や `PYTHONPATH` がある: 同梱の Python だけを使う（`-I`）
- 日本語や空白を含むフォルダー: 通信プログラムが起動する
- 上書き後: 前の版だけにあったファイルが残らない

---

### Task 1: ライセンス

**Files:** Create `LICENSE`、`device-host/LICENSE`、`packaging/licenses/*.txt`。Modify `device-host/pyproject.toml`

- [x] `LICENSE` に MIT、`device-host/LICENSE` に GPL-3.0 の全文を置く
- [x] `pyproject.toml` に `license = "GPL-3.0-or-later"` と `license-files = ["LICENSE"]` を書く
- [x] パッケージに文が入っていない部品のライセンス文を、公開元から `packaging/licenses/` に集める

### Task 2: アプリの改修

**Files:** Modify `DeviceHostProcess.cs`、`TileLayerFactory.cs` と、それぞれのテスト

**Interfaces:** `DeviceHostProcess.FindPython(string startDirectory)` の形は変えない。`<startDirectory>/device-host/python/python.exe` を先に探す

- [x] テスト `FindPython_PrefersTheBundledOne`、`FindPython_FallsBackToTheDevelopmentOne` を書き、前者の失敗を確かめる
- [x] `MissingPython_IsExplained` に、案内文が「入れ直し」を含むことを加える
- [x] User-Agent の期待値を `LocationConsole/0.1.0 (+https://github.com/fluxrozin/location-console)` に変える
- [x] 実装し、`dotnet test --solution LocationConsole.sln` を通す

### Task 3: ビルド

**Files:** Create `packaging/build.ps1`、`packaging/collect.py`、`packaging/LocationConsole.iss`。Modify `Directory.Build.props`、`.gitignore`、`packages.lock.json`

- [x] `build.ps1`: 発行 → Python の作成 → ライセンス文の収集 → 混入の検査 → インストーラー → ソースの ZIP
- [x] `collect.py licenses`: Python、NuGet、.NET、CPython のライセンス文を集める。1 つでも欠ければ失敗させる
- [x] `collect.py sources`: `uv.lock` の sdist を SHA-256 で照合して集める。GPL、LGPL、MPL の部品に sdist がなければ失敗させる
- [x] `LocationConsole.iss`: 設計書の第 4 節のとおり。`AppMutex=Local\LocationConsole`、`CloseApplications=no`
- [x] `pwsh packaging/build.ps1` が `dist/` に exe と ZIP を作ることを確かめる

### Task 4: 確認

- [x] 同梱の Python で `device-host` のテストを通す
- [x] 日本語と空白を含むフォルダーに入れ、模擬端末と設定、解除まで通信する
- [x] ターミナルから標準の場所に入れ、起動、起動中の上書きと削除、上書き、無人の削除を試す
- [x] README を更新する
