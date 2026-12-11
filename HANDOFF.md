# Pixiv Authors 交接

先讀 [AGENTS](AGENTS.md) 與 [架構契約](ARCHITECTURE.md)。目前基線是 SDK 2.0.0／Core 1.0.0 加上 M3 登入重試（交接版本 2026-11-26 M3；見最下方「2026-11-26 M3」與「2026-11-25 平台遷移」；其餘各節是 1.x 時期的歷史紀錄，版本號以這兩節為準）。早先的重構保留 SDK、public parser、儲存 schema 與單 DLL 發佈，新增刷新／關閉競態保護、可離線測試的 SauceNao 邊界，以及 CI 架構 gate。

## 從哪裡開始修改

| 需求 | 修改位置 | 必跑證據 |
| --- | --- | --- |
| filename／folder／URL 辨識 | 原本兩個 public parser | parser signature gate；新舊輸入的行為案例 |
| Pixiv schema／HTTP | `PixivApiClient` | injectable handler 測試；404／schema／transient 分類 |
| 去重、刷新、avatar 發佈 | `PixivFetchCoordinator` | [刷新競態測試](SceneGallery.Plugin.PixivAuthors.Tests/PixivRefreshTests.cs)、既有 caller-cancellation 測試 |
| cache | 插件 wrapper | persistence 既有測試；舊 JSON 仍可讀 |
| 設定宣告、1.x `settings.json` 匯入、secret | `PixivSettings` | [設定與 secret 測試](SceneGallery.Plugin.PixivAuthors.Tests/PluginSettingsSecretStorageTests.cs) |
| 作者頁網址、作者作品清單 | `PixivAuthorUrlParser`、`PixivApiClient.FetchAuthorArtworkIdsAsync` | [作者作品清單測試](SceneGallery.Plugin.PixivAuthors.Tests/PixivAuthorPostListTests.cs) |
| reverse search response | `SauceNaoResponseParser` | [SauceNao 離線測試](SceneGallery.Plugin.PixivAuthors.Tests/SauceNaoTests.cs) |
| tag 文章／翻譯／alias | `PixivTagParser`、`PixivTagLanguage`、`PixivAliasDetector` | [tag payload 與 alias 測試](SceneGallery.Plugin.PixivAuthors.Tests/PixivTagDictionaryTests.cs)、[alias 反例](SceneGallery.Plugin.PixivAuthors.Tests/PixivAliasDetectorTests.cs) |
| tag 去重、TTL、關閉 | `PixivTagDictionary`、`TagDiskCache`、`PixivRuntime` | tag cache 重讀與 [生命週期測試](SceneGallery.Plugin.PixivAuthors.Tests/PixivLifetimeTests.cs) |
| Windows JPEG 編碼 | `SauceNaoImageEncoder` | 純像素測試＋真實 Windows 圖片人工驗證 |
| 登入重試、Sign in／Sign out、WebView session | `PixivApiClient.FetchJsonAsync`（規則）、`PixivSignedInFallback`（狀態）、`PixivWebViewClient`（WebView） | [登入重試離線測試](SceneGallery.Plugin.PixivAuthors.Tests/PixivSignedInFallbackTests.cs)、架構測試的 WebView 規則 |
| 所有權與關閉 | `PixivRuntime` | [生命週期測試](SceneGallery.Plugin.PixivAuthors.Tests/PixivLifetimeTests.cs)、Core drain 測試 |

新增 service 時先在 ARCHITECTURE 描述責任和允許方向，再加入明確型別集合的 architecture gate。不要擴大 SDK、公開 class 或改 shared package 來掩蓋局部需求。真正契約變更需要獨立 ADR、相容策略與新舊案例；禁止單純放寬 gate。

## 驗證與發佈

一般獨立 checkout，先設定 GitHub Packages 的合法環境認證，再執行：

```powershell
rtk pwsh -NoProfile -File eng/Verify-Plugin.ps1
```

此入口執行 Release `dotnet test`，檢查插件和測試專案的 SDK `2.0.0`／Core `1.0.0` compile-only 參考（拒絕其他 `SceneGallery.*` 套件）、無 sibling ProjectReference 與 repo 外的 `Compile` 連結、shipping output 沒有 SDK／Core／WebView2／test DLL，驗證產出的 `plugin.json` 契約，並驗證三份文件的本機連結。所有驗證強制 `DeployPluginToApp=false`；普通 IDE build 原有的本機部署選項仍保留。

套件尚未發佈的工作區等效驗證，可將外部明確指定的 local-feed config、空白隔離 package cache 與 artifacts 目錄傳入 `-NuGetConfig`、`-PackagesPath`、`-ArtifactsPath`。不要把 local feed 寫入本 repo 的 NuGet.config，也不要將這種驗證誤稱為遠端套件已可取得。

Build／Release workflow 均執行同一個 gate。release 使用同一個版本參數先驗證，再複製 `SceneGallery.Plugin.PixivAuthors-{version}.dll`。SDK `2.0.0` 與 Core `1.0.0` 套件必須先可從 GitHub Packages 還原，才可正式發佈 plugin；本次工作本身不含 push／package publish／release。

## 本次修正證據與剩餘人工驗證

- 重構前已執行 `PixivRefreshTests` 三案，全部重現失敗：舊回應覆寫新 cache、舊 finally 移除替代操作、舊 avatar 覆寫新狀態。`Dispose_RejectsNewFetches` 也先重現 admission 缺口；修改後全部通過。
- 生命週期測試涵蓋 caller 全部取消後共享 producer 仍被追蹤、忽略取消的 encoder 超過 deadline 時延後 persistence、關閉後拒絕新工作及重複 Dispose。另以可注入的 preview-commit barrier 固定 Dispose 時機，驗證提升為磁碟 cache 仍受 producer drain 保護；晚到的 author response 與 preview promotion 都實際重讀 JSON，確認 final flush 沒有遺失寫入。
- 既有 negative cache、schema failure、offline retry、caller cancellation、debounced persistence／DPAPI 測試保留；新增 SauceNao multipart／encoder seam／parser／秘密診斷與實際編譯架構測試。網路測試不對外請求。
- Windows codec 搬移索引：基準 commit `51d93cbbb6f0a99c038d1686e22e5bc4492171a2` 的 `SauceNaoClient.cs:60-95` 對應現在 `SauceNaoImageEncoder.cs:10-41`。WinRT 解碼、EXIF orientation、BGRA、white compositing、JPEG encoding 及 stream 讀回的呼叫順序保留；private method 改成 injectable `Task<Stream>` seam。
- 另已在 Windows `10.0.26100`／.NET `10.0.12` 實際呼叫正式 Release DLL 的 `SauceNaoImageEncoder.EncodeAsync`，不是 encoder mock：自產 8×6 全透明 PNG 編成 631-byte JPEG，WinRT 再解碼維持 8×6 且所有像素為白色；3×2 純紅 PNG 編成 634-byte JPEG，維持 3×2 且所有像素符合紅色（JPEG 色差容許 8）。probe 不讀使用者圖片、不用 API key、不呼叫網路，每案例 20 秒、程序外部 45 秒 deadline；本次約一秒完成。原始 fixture、JPEG、stdout／stderr、DLL SHA256 與 JSON 結果保存在工作區 `validation/plugin-refactor-20260922/pixiv-codec-probe/results`。
- 上述真實 codec 驗證尚未覆蓋 EXIF 旋轉、宿主 UI 取消與 live reverse-search 服務；這些仍需後續驗證。HTTP／encoder seam 的取消傳遞已有離線測試，不能等同於 UI 或外部服務驗證。
- 原有兩個 public parsers、provider ID、設定鍵與原有 `authors.json`／`artworks.json` schema 不變；SDK 套件基線依使用者決定由原計畫的 `1.0.0` 改為現有 `1.3.0`，runtime assembly identity 仍為 `1.0.0.0`。新增 `ITagDictionaryProvider` 與 `tags.json`，tag cache schema `0` 記錄可讀但會視為 miss 重新抓取，以補 `AliasOf`；原 cache 不需遷移。回退原有功能程式時仍能讀正式 JSON／avatar；staging 檔不是快取 schema。
- tag lifetime 缺陷先以 `Dispose_TracksTagProducerAfterItsOnlyWaiterCancels` 重現失敗（caller 取消後，`DisposalCompletion` 過早完成）。現在共享 tag producer 自行加入 runtime drain，HTTP 使用 shutdown token，等待者只取消自己；新測試亦檢查另一個等待者仍拿到文章、只發一個請求且 `tags.json` 重讀成功。`Lazy` 避免並行 `GetOrAdd` value factory 各自啟動請求，worker 在啟動時重查 cache，避免前一代剛完成時重複網路請求。
- SDK 1.3.0 的 tag parser、語言與 alias 案例是離線 payload／cache 測試；尚未對 Pixiv live tag endpoint、宿主 tag cloud UI 或真實使用者語言切換做人工整合驗證。
- 2026-09-26 以宿主工作區的明確 local feed、獨立 package cache／artifacts 跑 `eng/Verify-Plugin.ps1`：**125/125 通過、0 warnings**，含精確的 19 類型 production inventory、SDK 版本／capability、依賴方向、shipping output 與本地文件連結檢查。因執行環境不能連 nuget.org，這次本機驗證設 `NuGetAudit=false`；沒有宣稱完成遠端套件或 CI 驗證。驗證產物在工作區 `validation/plugin-refactor-20260922/pixiv-sdk13-final`。
- 最終全工作區 gate 使用 SDK1.3 fresh local feed 與新輸出再次 **125/125 通過**，證據位於主程式 `artifacts/plugin-workspace/d2ba7560c24246ecb11a173b2518d9f3/PixivAuthorsPlugin`。另用該 gate 的正式 DLL 重跑真實 WinRT codec，兩個合成 PNG→JPEG 案例皆通過，結果在工作區 `validation/plugin-refactor-20260922/pixiv-codec-probe/results-sdk13-final/codec-result.json`；型別 inventory 現亦涵蓋子命名空間。

## 2026-09-27 發布候選驗證

遠端既有最新 release/tag 為 `0.0.5`，且 `origin/master` 已納入原有 `agent/pixiv-fetch-coordinator` commit；本次候選版為 `v0.0.6`。以正式注入版本 `0.0.6`、SDK `1.3.0`、Common/Secrets `0.2.0` 及明確的本機 NuGet feed 執行 `eng/Verify-Plugin.ps1`，**125/125 通過**，並通過組件／套件邊界、發佈輸出及文件連結檢查。測試輸出位於此 checkout 的 `bin/release-validation/artifacts`（Git 忽略）。編譯採 `UseSharedCompilation=false` 避免沙箱外的 Roslyn shared compiler 無法寫入隔離輸出；`NuGetAudit=false` 僅用於無法連線 nuget.org 的本機環境，不代表已完成遠端套件安全稽核。這項驗證使用本機套件來源，官方 GitHub Packages 還原及遠端 Release workflow 須在依賴套件發佈後另行確認。

## 2026-09-27 遠端發版結果

- 來源 commit `cd0c0a710fc50d3e5153ed4c71e1b83615a955ed` 已快進至 `master`；[Build CI](https://github.com/LowTechMaker/pixiv-data-plugin/actions/runs/36270005031) 在 repo 正式 NuGet.config／GitHub Packages 設定下通過完整 gate。標註式 tag `v0.0.6` 指向該 commit；[Release CI](https://github.com/LowTechMaker/pixiv-data-plugin/actions/runs/36270118308) 的驗證、打包與發佈步驟均通過。
- [GitHub Release v0.0.6](https://github.com/LowTechMaker/pixiv-data-plugin/releases/tag/v0.0.6) 提供 `SceneGallery.Plugin.PixivAuthors-0.0.6.dll`；下載後 SHA256 為 `fefb1df1df86125eff086853a0c4dd909d95c444f88c8910aa35aec27b8444a8`，符合 GitHub asset digest，組件版本為 `0.0.6.0`。以公開宿主 v0.4.0 正式 ZIP 內的 SDK DLL 做獨立載入測試，plugin type、`IArtworkMetadataRefresher`、`ITagDictionaryProvider` 等所有介面均可解析。舊宿主 v0.3.0 的 SDK 缺少相關型別，不能載入此版；使用者應搭配 v0.4.0 或更新宿主。
- 本段遠端結果記錄於 tag 發佈後的文件提交；tag 仍指向已由 Release CI 驗證的來源。真實 Pixiv/SauceNao 網路、tag endpoint、host UI 及語言切換仍屬前節列出的人工驗證範圍。

## 2026-11-25 平台遷移到 SDK 2.0.0／Core 1.0.0（ADR-005 插件平台）

本節取代上方各節的 SDK `1.3.0`／Common `0.2.0`／`1.0.0.0` 敘述；那些是遷移前的歷史證據。遷移保留了先前他人未提交的工作（`PixivAuthorUrlParser`、`IAuthorPostSource` 作者作品清單與其測試），並未 commit。

- **套件**：csproj 改引用 `SceneGallery.PluginSdk` `2.0.0` 與 `SceneGallery.PluginCore` `1.0.0`（compile-only：`PrivateAssets="all"`、`ExcludeAssets="runtime"`），移除 `SceneGallery.PluginCommon`／`PluginCommon.Secrets` 原始碼套件。rate limit、原子寫入、debounce、drain、`DisposalDeadline`、DPAPI 與舊設定讀取改由 Core 提供。
- **`plugin.json`**：由 SDK build targets 從 csproj 的 `SceneGalleryPlugin*` 屬性產生（`id = pixiv`、`name = Pixiv Authors`、`assembly`、`entryType`、`requires = {sdk 2.0, core 1.0}`、`browserProfiles = []`、`legacyStorageNames = ["Pixiv Authors"]`）。取代原本的 `AssemblyMetadata`。
- **能力**：`PixivAuthorPlugin` 實作 `IPlugin`（`InitializeAsync(IPluginContext, ct)`）並以同一個實例註冊 `IAuthorSource`、`IArtworkSource`、`IAuthorPostSource`、`ITagDictionary`、`IReverseImageSearch`，並實作 `IAsyncDisposable`。1.x 的 `FetchArtworkInfoAsync`／`RefreshArtworkAsync` 合併為 `FetchAsync(id, options)`（`Found`／`Gone`／`Failed`）。
- **設定**：`PluginSettings` 刪除，改為 `PixivSettings` 宣告三個設定並一次性匯入 1.x `settings.json`（含 DPAPI 的 SauceNao key）；舊檔不被改寫或刪除。設定值與 secret 保護由宿主負責。
- **契約不變**：`ProviderId = pixiv`、`PixivFilenameParser`／`PixivFolderNameParser` 的 public 簽章、`authors.json`／`artworks.json`／`tags.json`／avatar 檔案 schema 與設定屬性名稱。
- **測試與驗證腳本的契約更新（均為更新到 2.0 契約，沒有刪除測試或放寬規則）**：
  - `ArchitectureTests.cs`：能力與 public 方法改為 2.0 的精確清單；SDK／Core 參考鎖 `2.0.0.0`／`1.0.0.0` 且禁止其他 `SceneGallery.Plugin.`／`PluginCommon`／測試套件參考；`IPluginHost` 規則改為 `IPluginContext`；新增「Core 只被參照、不被編入，且沒有型別依賴 WebView」。
  - `FakePluginContext.cs`（新測試輔助）：同一物件可註冊於多個能力，`Capability<T>()` 依註冊型別挑選。`PluginSettingsSecretStorageTests.cs` 改測宣告、匯入與 secret 不外洩。
  - `eng/Verify-Plugin.ps1`：SDK 檢查 `1.5.0`→`2.0.0`，新增 Core `1.0.0` compile-only 檢查並拒絕其他 `SceneGallery.*` 套件；不再允許 `PluginCommon` 原始碼 `Compile` 例外（repo 外的 `Compile` 一律拒絕）；shipping 禁止 DLL 增加 `SceneGallery.PluginCore.dll`、`Microsoft.Web.WebView2.Core.dll`；新增 `plugin.json` 存在與內容檢查（id、assembly、entryType、requires、`legacyStorageNames`、空的 `browserProfiles`、指定 `-Version` 時比對版本）；指定 `-ArtifactsPath` 時 test results 也寫入該目錄。
- **驗證證據**：以工作區的 local feed 設定、隔離 package cache 與 artifacts 目錄（`validation/plugin-platform-20261125/pixiv`）執行 `eng/Verify-Plugin.ps1`：**167/167 通過**（0 failed、0 skipped、Release）。shipping 輸出只含插件 DLL、`plugin.json`、deps／runtimeconfig／pdb 與 `Microsoft.Windows.SDK.NET.dll`／`WinRT.Runtime.dll`，沒有 SDK／Core／WebView2／測試 DLL。測試不呼叫 live pixiv 或 SauceNao。
- **未驗證**：尚未在真實 2.0 宿主內載入此版本；宿主的 1.x `Pixiv Authors` 資料夾搬移到 `pixiv`、設定頁顯示、live Pixiv／SauceNao 與 EXIF 旋轉皆屬後續人工驗證。遠端套件發佈與 CI 未執行，版本號與 release 尚待決定；本次沒有 commit、push 或部署到宿主的 `Plugins` 資料夾。

## 2026-11-26 M3：登入重試（交接版本 2026-11-26 M3）

規則與邊界見 [ARCHITECTURE](ARCHITECTURE.md) 的「登入重試規則」與 ADR-008。本次未 commit，保留了既有未提交變更。

- **csproj**：宣告 browser profile `account`（`DefaultProfile="pixiv-account"`、`AllowSeparate="true"`、無 `LegacyFolder`）；比照 Fanbox 加入 WebView2 CsWinRT projection 屬性與 compile-only `Microsoft.Web.WebView2` `1.0.4370.26`（`ExcludeAssets="runtime;native"`）。Core 仍為 compile-only 參考，`CopyToAppPlugins` 排除清單不變。測試 csproj 比照 Fanbox 測試專案加入同樣的 projection 屬性與 WebView2 參考。
- **新型別**（皆 internal）：`PixivWebResponse`、`IPixivSignedInFetcher`、`IPixivWebSession`、`PixivSignedInFallback`、`PixivWebViewClient`。`PixivApiClient` 新增 `SignedInFallback` 屬性；作者、作品、作者作品清單三個查詢改由 `FetchJsonAsync` 統一處理匿名／登入回答。`PixivAuthorPlugin` 新增 `signIn`／`signOut` 動作；匿名請求與登入重試共用一個 rate limiter。
- **登入狀態判斷**：`www.pixiv.net` 有形如 `<數字>_<其餘>` 的 `PHPSESSID` cookie 即視為已登入；只在記憶體比對，從不記錄或寫入。Sign in 已登入時不開視窗；否則顯示 `https://accounts.pixiv.net/login?return_to=https%3A%2F%2Fwww.pixiv.net%2F`，每 2 秒檢查、最多 5 分鐘。Sign out：共用 profile 刪除全部 cookie（同時登出 Fanbox，動作說明已註明），獨立 profile 清除瀏覽資料。
- **測試**：新增 [PixivSignedInFallbackTests](SceneGallery.Plugin.PixivAuthors.Tests/PixivSignedInFallbackTests.cs)（fake HTTP handler＋fake `IPixivWebSession`，完全離線）：匿名成功不建立 session、`error=true`／404／401／403 重試同一 URL、登入也 not-found 才 `Gone`、無法解析的登入回答保留 `Gone`、雙重 403 為 `Failed`、5xx 不重試、無 WebView2 只記錄一次、未登入後不再檢查直到 Sign in、Sign out 後停止、`Stopping` 取消進行中重試、Dispose 拆除 session、作者與作品清單的登入重試、動作說明含 Fanbox／`pixiv-account`／「Separate sign-in」。`FakePluginContext` 改為記錄動作並提供 `Stop()`。`ArchitectureTests` 依 ADR-008 更新（未刪除或放寬既有規則；WebView 規則由「全部禁止」改為「只允許 `PixivWebViewClient`」）。
- **`eng/Verify-Plugin.ps1`**：只把 `browserProfiles` 必須為空的檢查換成 Fanbox 的單一 profile 檢查（slot `account`、`defaultProfile = pixiv-account`、`allowSeparate = true`），並額外要求沒有 `legacyFolder`（Fanbox 有舊資料夾、pixiv 沒有）。其他檢查兩邊已一致，包括 shipping 不得含 `Microsoft.Web.WebView2.Core.dll`。
- **未驗證**：
  - 本次**沒有執行 build 或測試**（依指示），新測試與架構測試尚未實際編譯或通過。
  - **沒有呼叫 live pixiv**。R-18 與限登入作品的匿名回應形狀（404、`error=true` 或 401／403，以及作者 API 的 schema）未確認；若匿名回應是 200 且內容不同，就不會觸發重試。
  - `PHPSESSID` 的 `<數字>_` 格式、`NavigateWithWebResourceRequest` 對 JSON URL 的行為與 `document.body.innerText` 讀取均未在真實 WebView2 驗證。
  - 尚未在宿主內實測 Sign in／Sign out 視窗、與 Fanbox 共用 profile 的互動、「Separate sign-in」切換，以及關閉期限內的 WebView 拆除。
