# 検索履歴とお気に入り 実装計画

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** 前に選んだ地点と名前を付けた地点を、探し直さずに候補（赤いピン）へ戻せるようにする。

**Architecture:** 地点の保存は、WPF に依存しない Core の `PlaceBook` が持つ。検索欄の下の一覧は `PlacePanel` が状態を持ち、`MainWindow` は入力の受け渡しと地図の移動だけを行う。端末を扱う `MainViewModel` は変えない。

**Tech Stack:** .NET 10、WPF、CommunityToolkit.Mvvm 8.4.2、System.Text.Json、xUnit v3（依存の追加なし）

**Spec:** `docs/superpowers/specs/2026-12-31-history-favorites-design.md`

## Global Constraints

- **コミット、プッシュ、公開をしない。** 各タスクの終わりに `git status --short` で変更範囲を確認する。
- 一覧から選んでも iPhone には送らない。送るのは「この位置に設定」だけ。
- 履歴は新しい順に 20 件まで。お気に入りは上限なし、登録順。
- 検索欄に直接入れた座標は、履歴に残さない。
- 保存先は `%LOCALAPPDATA%\LocationConsole\places.json` だけ。`recovery.json` の内容と動作は変えない。
- 保存の失敗で、位置の設定と解除を止めない。例外を画面の外へ出さない。
- テスト: `dotnet test --solution LocationConsole.sln`（変更前は 188 件合格）。

## この計画で決めたこと

- 履歴の「同じ地点」は、名前、詳細、座標がすべて同じもの。お気に入りは座標で見分け、同じ座標は 1 件だけにする（名前を変えても ★ のままにするため）。
- 登録済みの行は ★ になり、押すと登録を外す。
- 「入力した座標」の結果には ☆ を出さない。選んでから「今の地点を登録」で名前を付ける。
- 「今の地点を登録」で保存するのは、名前を確定した時点の赤いピンの地点。
- 履歴とお気に入りは、選ぶと閉じる。検索結果は、見比べられるよう今までどおり残す。履歴は地図のクリックでも閉じる。
- 履歴から選ぶと先頭へ移る。お気に入りから選んでも、履歴には足さない。
- 履歴が空なら一覧を出さない。キーボードでは、空の検索欄で ↓ を押すと開く。
- 模擬端末のときは `places-simulated.json` を使い、普段の記録と混ぜない。

## Review Focus

1. `places.json` が壊れている、または範囲外の座標を含む → 退避して空で始め、起動も設定もできる（Task 1）
2. 起動時に別のソフトがファイルを開いている → 読めなかった記録を、後の保存で上書きしない（Task 1）
3. 保存に失敗した → 変更は画面に残り、失われることを知らせる（Task 1・2）
4. 検索の応答を待つ間に ⭐ を押す → 後から届いた結果で、お気に入りの一覧が置き換わらない（Task 2・3）
5. 名前の入力中に Esc や Enter を押す → Esc は入力だけをやめ、ピンを消さない。Enter は登録だけを行い、送信しない（Task 2・3）

## File Structure

```text
src/LocationConsole.Core/
  AtomicFile.cs            再試行つきの読み込みと、置き換えによる書き込み（RecoveryStore から移す）
  Places/PlaceBook.cs      履歴とお気に入りの規則と保存
  Search/PlaceSearch.cs    「座標の入力」の印を結果に足す
src/LocationConsole/
  PlacePanel.cs            検索欄の下の一覧の状態
  MainWindow.xaml(.cs)  App.xaml.cs
tests/LocationConsole.Tests/
  PlaceBookTests.cs  PlacePanelTests.cs
```

---

### Task 1: 地点の保存（PlaceBook）

**Files:** Create `AtomicFile.cs`、`Places/PlaceBook.cs`、`PlaceBookTests.cs`。Modify `RecoveryStore.cs`

**Interfaces（Produces）:**

```csharp
internal static class AtomicFile // LocationConsole.Core
{
    static byte[] Read(string path);                       // 6 回まで、100 ms 間隔
    static void Write(string path, Action<Stream> write);  // .tmp に書き、flushToDisk の後に置き換える
}

public sealed class PlaceBook // LocationConsole.Core.Places。Place は Core.Search の既存の型
{
    public const int MaxHistory = 20;
    public static PlaceBook Load(string path);             // 例外を投げない
    public IReadOnlyList<Place> History { get; }           // 新しい順
    public IReadOnlyList<Place> Favorites { get; }         // 登録順
    public string Problem { get; }                         // 読み書きの問題。なければ空
    public bool IsFavorite(GeoCoordinate coordinate);
    public void AddHistory(Place place);
    public void RemoveHistory(Place place);
    public void ClearHistory();
    public void AddFavorite(Place place);                  // 登録済みの座標なら何もしない
    public void RenameFavorite(GeoCoordinate coordinate, string name);
    public void RemoveFavorite(GeoCoordinate coordinate);
}
```

JSON は `{"history":[…],"favorites":[…]}`、要素は `{"name","detail","latitude","longitude"}`。名前は前後の空白を除き、空なら追加も変更もしない。

`Problem` の文（保存に成功したら空に戻す。読めなかったファイルがある間は 2 番目のまま）:

| 状況 | 文 |
|---|---|
| 壊れていた | `前回の履歴とお気に入りを読めなかったため、空で始めました。元のファイルは places.broken.json に残しています。` |
| 開けなかった | `履歴とお気に入りのファイルを開けませんでした。今回の変更は保存されません。アプリを起動し直してください。` |
| 書けなかった | `履歴とお気に入りを保存できませんでした。アプリを閉じると、今回の変更は失われます。` |

- [ ] **Step 1: 失敗するテストを書く**（保存先は `RecoveryStoreTests` と同じく一時フォルダー）

| テスト | 確認する内容 |
|---|---|
| `Changes_SurviveRestart` | 履歴 2 件とお気に入り 2 件が、`Load` し直しても同じ順で、座標も完全に一致する |
| `History_MovesSamePlaceToTop` | A、B、A の順に足すと `[A, B]` |
| `History_KeepsNewest20` | 21 件足すと 20 件になり、最初の 1 件が消える |
| `RemoveAndClearHistory_KeepFavorites` | 履歴の削除と全消去で、お気に入りは変わらない |
| `Favorite_IsUniqueByCoordinate` | 同じ座標を別の名前で足しても 1 件で、名前は元のまま |
| `RenamedFavorite_KeepsOrderAndStar` | 名前を変えても順番は同じで、`IsFavorite` は true |
| `BlankName_IsIgnored` | `" "` での追加と変更は、何も変えない |
| `CorruptFile_IsSetAside`（Theory） | `{`、`null`、`{"history":null,"favorites":[]}`、名前が `null`、緯度 91 → 両方空、`Problem` は 1 番目、元の内容が `places.broken.json` に残る |
| `LockedFile_IsNeverOverwritten` | `FileShare.None` で開いたまま `Load` → `Problem` は 2 番目。解放後に `AddHistory` しても、元の内容のまま |
| `FailedSave_KeepsChangeAndRecovers` | `FileShare.Read` で開いたまま `AddFavorite` → 一覧に残り、`Problem` は 3 番目。解放後の次の変更で両方保存され、`Problem` は空 |

- [ ] **Step 2:** テストを実行し、`PlaceBook` がないためにコンパイルできないことを確認する
- [ ] **Step 3:** `RecoveryStore` の `ReadFile` と `Write` の中身を `AtomicFile` に移し、`PlaceBook` を実装する
- [ ] **Step 4:** 全テストが合格し、`RecoveryStoreTests` を変更していないことを確認する

### Task 2: 一覧の状態（PlacePanel）

**Files:** Create `PlacePanel.cs`、`PlacePanelTests.cs`。Modify `PlaceSearch.cs`、`PlaceSearchTests.cs`

**Interfaces:**
- Consumes: Task 1 の `PlaceBook`
- Produces:

```csharp
// PlaceSearch.cs: 座標の組を読んだ結果だけ true
public sealed record PlaceSearchResult(IReadOnlyList<Place> Places, string Attribution, bool IsTypedCoordinate = false);

public enum PanelKind { Closed, Results, History, Favorites }

public sealed record PlaceRow(Place Place, PanelKind Kind, bool IsFavorite, bool CanStar);

public sealed class PlacePanel(PlaceBook book) : ObservableObject
{
    public event Action<GeoCoordinate>? Picked;
    public PanelKind Kind { get; }
    public IReadOnlyList<PlaceRow> Rows { get; }
    public string Note { get; }            // 結果の出典や案内と、book.Problem を改行でつなぐ
    public GeoCoordinate? Candidate { get; set; }   // MainWindow が MainViewModel から写す
    public bool CanRegister { get; }       // 候補があり、地図に表示でき、未登録
    public string RegisterText { get; }    // 「＋ 今の地点を登録」。登録済みなら「今の地点は登録済みです」
    public bool IsNaming { get; }
    public string NamingLabel { get; }     // 「今の地点の名前」か「「自宅前」の新しい名前」
    public string NameText { get; set; }
    public void ShowResults(PlaceSearchResult result, string note);
    public void OpenHistory();             // 履歴が空なら何もしない
    public void ToggleFavorites();
    public void Close();
    public void Pick(PlaceRow row);
    public void ToggleStar(PlaceRow row);
    public void Remove(PlaceRow row);      // Kind に応じて履歴かお気に入りから消す
    public void ClearHistory();
    public void StartRegister();
    public void StartRename(PlaceRow row);
    public RelayCommand ConfirmNameCommand { get; } // 名前が空白だけなら押せない。新規登録では CanRegister も要る
    public void CancelNaming();
}
```

`StartRegister` の名前の初期値は、最後に選んだ行の座標が候補と同じならその名前、違えば空。お気に入りが空のときの案内は `お気に入りはまだありません。`。

- [ ] **Step 1: 失敗するテストを書く**

| テスト | 確認する内容 |
|---|---|
| `PickedResult_GoesToHistory_AndStaysOpen` | `Picked` が 1 回、履歴に 1 件、`Kind` は `Results` |
| `TypedCoordinate_IsPickedButNotRemembered` | `Picked` は起き、履歴は空、`CanStar` は false |
| `UndisplayablePlace_IsNotPicked` | 緯度 89 → `Picked` なし、履歴なし、`Note` は `この地点は極に近く、地図に表示できません。` |
| `PickFromHistory_MovesToTop_AndCloses` | 2 件目を選ぶと先頭へ移り、`Closed` |
| `PickFavorite_Closes_WithoutHistory` | `Picked` が起き、履歴は空、`Closed` |
| `EmptyHistory_DoesNotOpen` / `RemovingLastHistory_Closes` | どちらも `Closed` |
| `FavoritesButton_Toggles` | 開く、閉じる。履歴が開いていれば、お気に入りに切り替わる |
| `Star_UpdatesRows` | 押すたびに、同じ行の `IsFavorite` が切り替わる |
| `Register_UsesPinAtConfirmation` | 名前の入力中に `Candidate` を B に変えて確定 → B が登録される |
| `Register_PrefillsPickedName` | 選んだ「大阪城」が候補なら `大阪城`、別の候補なら空 |
| `Register_NeedsNewDisplayablePin` | 候補なし、緯度 89、登録済みの座標では `CanRegister` が false |
| `Rename_ChangesOnlyName` | 候補がなくても確定でき、座標は同じ |
| `CancelNaming_KeepsPanelOpen` | 登録されず、`Kind` は `Favorites` のまま |
| `SaveFailure_IsShownAndPanelStays` | 書けない状態で履歴から選ぶ → `Picked` は起き、一覧は開いたまま、`Note` に Task 1 の 3 番目の文 |

`PlaceSearchTests` には、座標の組だけ `IsTypedCoordinate` が true になる確認を足す。

- [ ] **Step 2:** テストを実行し、型がないためにコンパイルできないことを確認する
- [ ] **Step 3:** `PlacePanel` を実装し、`PlaceSearchResult` に印を足す
- [ ] **Step 4:** 全テストが合格することを確認する

### Task 3: 画面

**Files:** Modify `MainWindow.xaml(.cs)`、`App.xaml.cs`

**Interfaces:** Consumes: Task 2 の `PlacePanel`。Produces: `MainWindow(MainViewModel model, PlacePanel places, string tileDirectory)`

- [ ] **Step 1: 一覧を置く** — 「検索」の右に ⭐ ボタン（読み上げ名「お気に入り」）を足す。`ResultPanel` の `DataContext` を `PlacePanel` にし、上から次の順に並べる。

| 部分 | 出す条件 |
|---|---|
| 「最近の地点」と「すべて消去」 | `History` |
| 登録ボタン（`RegisterText`） | `Favorites` で、名前の入力中でない |
| `NamingLabel`、入力欄（最大 100 文字）、「保存」「やめる」 | `IsNaming` |
| 行: ☆/★、名前と詳細、「名前を変更」、× | ☆/★ は `CanStar` かつお気に入り以外、「名前を変更」は `Favorites`、× は `History` と `Favorites` |
| `Note` | 空でない |

記号だけのボタンには、`大阪城をお気に入りに登録` のように、地点名の入った読み上げ名とツールチップを付ける。

- [ ] **Step 2: 操作をつなぐ**

| 操作 | 動作 |
|---|---|
| 空の検索欄をクリック、または ↓ | `OpenHistory` |
| 検索欄に文字を入力 | `History` なら `Close` |
| 検索 | 進行中の表示も結果も `ShowResults` で出す |
| ⭐ | 進行中の検索を取り消してから `ToggleFavorites`。空の検索欄のクリックで履歴を開くときも取り消す |
| 地図のクリック | `History` なら `Close`。`Favorites` は登録に使うため閉じない |
| 名前の入力中の Enter / Esc | `ConfirmNameCommand` / `CancelNaming`。どちらも `Handled` にする |
| それ以外の Esc | 今までどおり検索を取り消して閉じ、検索欄へ戻る |
| 名前の入力を開始 | 入力欄にフォーカスを移し、全選択する |
| `Picked` | `PickOnMap` の後、ズーム 16 で中央に出す（今の `OnPickResult` と同じ） |

`ShowModel` で `places.Candidate = _model.Candidate` を写す。

- [ ] **Step 3: 起動をつなぐ** — `App.xaml.cs` で `PlaceBook.Load` を呼ぶ。通常は `places.json`、模擬端末では `places-simulated.json`。
- [ ] **Step 4:** 全テストと、警告なしの `dotnet build LocationConsole.sln -c Release` を確認する
- [ ] **Step 5: 模擬端末（`normal`）で確認する** — 検索 → 選ぶ → 履歴に出る。地図をクリック → 登録 → 名前を変更 → 起動し直しても残る。検索中に ⭐ → 一覧が置き換わらない。名前の入力中の Esc でピンが残る。最小の大きさ（640×480）でも操作できる。確認で作った `places-simulated.json` は、最後に消す。

### Task 4: 文書

**Files:** Modify `README.md`、`docs/superpowers/specs/2026-12-30-location-console-design.md`

- [ ] **Step 1:** README の「使い方」に、履歴とお気に入りの使い方を足す
- [ ] **Step 2:** README の「PC に保存するのは次の 2 つ」を 3 つに改め、次を書く: `places.json` には地点の名前と座標が入る。履歴は「すべて消去」で消せる。壊れて読めなかったときの `places.broken.json` にも同じ内容が残るので、不要なら消す
- [ ] **Step 3:** 初版の設計書の「対象外」の「履歴」に、新しい設計書へのリンクを付ける
- [ ] **Step 4:** `git status --short` で、計画したファイル以外に変更がないことを確認する
