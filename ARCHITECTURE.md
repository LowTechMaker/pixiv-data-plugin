# Pixiv Authors 架構契約

本文件描述維護時必須保留的邊界；執行證據在 [ArchitectureTests](SceneGallery.Plugin.PixivAuthors.Tests/ArchitectureTests.cs) 與 [驗證入口](eng/Verify-Plugin.ps1)。變更流程見 [HANDOFF](HANDOFF.md)。

## 責任與依賴方向

| 元件 | 責任 | 不得承擔的責任 |
| --- | --- | --- |
| `PixivAuthorPlugin` | SDK 2.1 能力適配（註冊 `IAuthorSource`／`IArtworkSource`／`IAuthorPostSource`／`ITagDictionary`／`IReverseImageSearch`／`IAccountStatus`）、設定宣告與舊檔匯入、組合 runtime | HTTP、JSON 解析、共享 fetch／關閉計數 |
| `PixivRuntime` | 擁有 client、shutdown token、producer drain；reverse-search SDK 映射；登入狀態的組合（session 檢查→名稱查詢→`AccountStatus`） | 提供 parser 或決定 cache TTL |
| `PixivFetchCoordinator` | 去重、force refresh、cache promotion、author generation 與 avatar 發佈；登入帳號名稱查詢（唯讀 author cache＋記憶體 memo） | 自建 HTTP handler、Windows 編碼、把登入帳號 id 寫入 cache 或 log |
| `PixivApiClient` | 匿名 HTTP／重試、Pixiv response 檢查（匿名與登入回應共用同一組 interpreter）、決定何時向 `IPixivSignedInFetcher` 重試、avatar staging；帳號名稱的單次匿名查詢（不記錄 id／URL／回應） | 寫入 cache、決定哪個 refresh 可以發佈、依賴 WebView 或 browser profile |
| `PixivSignedInFallback`（`IPixivSignedInFetcher`） | 登入 session 的延遲建立、未登入／無 WebView2 的 session 內記憶、與 host `Stopping` 連結取消、Sign in／Sign out 狀態、登入狀態檢查（並據以更新 `KnownSignedOut`）、交給 drain 的 teardown | 解析 JSON、直接依賴 WebView／`PixivWebViewClient`（只經 `IPixivWebSession`）、查詢名稱 |
| `PixivWebViewClient`（`IPixivWebSession`） | 唯一依賴 Core `WebViewPage` 的型別：`account` profile lease、限速的 `www.pixiv.net/ajax` GET、cookie 存在性判斷與帳號數字 id 擷取、登入視窗、登出 | 解析 pixiv JSON、讀出或記錄 cookie 值（數字 id 以外）、決定 Found／Gone |
| `PixivTagDictionary` | tag `(language, tag)` 去重、從 API 結果到 cache 的流程；完整 producer 登記在 runtime drain | 自行擁有 HTTP／SDK、讓 caller 取消共用 producer |
| `PixivTagParser`／`PixivTagLanguage`／`PixivAliasDetector` | 純 payload 解析、BCP-47 對 Pixiv 語言映射、保守 alias 判斷 | 網路、快取、host、runtime |
| `SauceNaoClient` | multipart HTTP 與 transport 所有權 | Windows bitmap 細節、cache、SDK result 映射 |
| `SauceNaoResponseParser` | 純 JSON 政策：選最高相似度的完整 Pixiv 結果 | HTTP、檔案、host、runtime |
| `SauceNaoImageEncoder` | Windows 解碼、透明像素白底合成、JPEG 編碼 | HTTP、JSON、provider policy |
| `AuthorDiskCache`／`ArtworkDiskCache`／`TagDiskCache` | 插件自己的 JSON schema、鍵、TTL | HTTP、coordinator、runtime |
| `PixivSettings` | 設定鍵與宣告（`SettingDefinition`）、一次性匯入 1.x `settings.json`、讀取 destination／SauceNao key | 自行保存設定值（宿主擁有 `host-settings.json`）、HTTP、runtime |
| `SceneGallery.PluginCore`（外部組件） | debounce、原子寫入、rate limit、關閉 drain／deadline、DPAPI、舊設定讀取 | provider ID／schema／TTL／SDK 能力 |

所有下層禁止依賴 `PixivAuthorPlugin`。public parser 維持原本 namespace；內部依賴 gate 使用明確型別集合，不為分層測試搬動 public API。
`ArchitectureTests` 另外精確列舉插件根命名空間及子命名空間的所有 top-level 型別；新增類別若沒有更新此責任表及對應依賴規則，CI 會失敗。

主要依賴方向：`PixivAuthorPlugin → PixivRuntime → {PixivFetchCoordinator, PixivTagDictionary, SauceNaoClient, PixivSignedInFallback}`；`PixivApiClient → IPixivSignedInFetcher`（介面，由 runtime 注入 `PixivSignedInFallback`）、`PixivSignedInFallback → IPixivWebSession`（production 由入口以工廠注入 `PixivWebViewClient`）；coordinator 與 tag 字典只向各自 HTTP client、純解析／政策和磁碟 cache 取資料，HTTP、純解析及持久化元件不回頭依賴 runtime 或入口。`PluginOperationDrain` 由 runtime 建立並借給兩種共享 producer；它只管理生命週期，不決定 Pixiv 的 TTL、鍵或 JSON。

## 公開契約與套件

- 單一發佈組件 `SceneGallery.Plugin.PixivAuthors.dll`。public 型別只有 `PixivAuthorPlugin`、`PixivFilenameParser`、`PixivFolderNameParser`，皆在 `SceneGallery.Plugin.PixivAuthors`。
- `plugin.json` 由 SDK build targets 從 csproj 產生：`id = pixiv`、`name = Pixiv Authors`、`entryType = SceneGallery.Plugin.PixivAuthors.PixivAuthorPlugin`、`requires = {sdk 2.1, core 1.0}`（SDK 2.1 套件的 build targets 寫入）、`browserProfiles = [{slot = account, defaultProfile = pixiv-account, allowSeparate = true}]`（沒有 `legacyFolder`；預設與 Fanbox 共用 `pixiv-account` 登入，使用者可在設定中開「Separate sign-in」分開）、`legacyStorageNames = ["Pixiv Authors"]`（讓宿主把 1.x 的 `Pixiv Authors` 資料夾搬到 `pixiv`）。`id` 是使用者資料夾的鍵，不得更改。
- WebView2：比照 Fanbox，`Microsoft.Web.WebView2` 只作 compile-time 參考（`ExcludeAssets="runtime;native"`、`PrivateAssets="all"`、CsWinRT projection 排除 Core 參考、不複製 loader DLL）；shipping 輸出不得含 `Microsoft.Web.WebView2.Core.dll`，由宿主提供。
- Settings 動作：`signIn`（「Sign in to pixiv」）與 `signOut`（「Sign out of pixiv」）。說明文字必須告知預設與 Fanbox 共用（profile `pixiv-account`），除非設定中開啟「Separate sign-in」。動作以 runtime drain producer 執行，host token 與 shutdown token 連結。
- 入口保留無參數建構子；能力為 `IPlugin`、`IAuthorSource`、`IArtworkSource`、`IAuthorPostSource`、`ITagDictionary`、`IReverseImageSearch`、`IAccountStatus`（SDK 2.1，`Slot = account`）與 `IAsyncDisposable`，全部以同一個實例註冊，provider 能力用同一個 `ProviderId = pixiv`（反向搜尋與登入狀態不屬於 provider）。`TryParseFilename`、兩個 `TryParseFolderName` 與 tag 的 `FetchAsync` 是明確介面實作（兩個能力共用同名方法），其餘為 public；`ArchitectureTests` 以精確的方法名稱清單固定。
- `ProviderId = pixiv`、更新 URL 及 parser 的方法／constant 不變（名稱與更新 URL 改由 `plugin.json` 提供）。內部新增型別必須 internal。`IArtworkSource.FetchAsync(id, options)` 合併了 1.x 的 `FetchArtworkInfoAsync(saveToLocalCache)` 與 `RefreshArtworkAsync`：`PersistLocally` 對應舊 `saveToLocalCache`；`BypassCache` 走原 refresh 路徑（永遠寫入 cache，以取代舊副本）；回傳 `Found`／`Gone`（Pixiv 回 404 或 error 旗標）／`Failed`（逾時、5xx、回應形狀改變、其他 provider 的 id）。`CanRefresh = true`。
- SDK 套件固定 `2.1.0`（組件版本整個 2.x 仍為 `2.0.0.0`，架構測試照舊鎖 `2.0.0.0`）、Core 套件固定 `1.0.0`，兩者 `ExcludeAssets="runtime"`／`PrivateAssets="all"`；shipping 輸出不得含 `SceneGallery.PluginSdk.dll` 或 `SceneGallery.PluginCore.dll`（宿主在 default context 載入唯一一份 Core）。不再有 `PluginCommon`／`PluginCommon.Secrets` 原始碼套件。
- `NuGet.config` 將 `SceneGallery.*` 映射到 GitHub Packages。認證使用 `NuGetPackageSourceCredentials_SceneGalleryGitHub`，不提交 token；正式來源不得加入 local fallback。
- 測試專案獨立引用 `NetArchTest.Rules 1.3.2`；其 DLL 與 Mono.Cecil 不得進入插件產物。repo 不連結 sibling runtime／test source，也不依賴宿主 ProjectReference。

## 並行、取消與關閉

- author 操作依 author ID 去重；正常 caller 只用 `WaitAsync(callerToken)` 等候，caller 取消不能取消共享 producer 或其他 caller。
- 每個新的 author producer 有 operation identity 與遞增 generation。force refresh 取代目前登記；舊操作 finally 只能移除自己，不能移除替代操作。
- 新 generation 開始後，舊 generation 禁止寫 author cache 或最終 avatar。下載使用同目錄的唯一 `*.tmp`，只有 coordinator 在 generation lock 下可以同時 move avatar、更新 cache。落後操作丟棄自己的 staging file。
- artwork 去重鍵仍是 `artworkId:saveToLocalCache`。unsaved 結果在記憶體保存，之後 save=true 可提升至磁碟；提升也必須先以 drain 登記為 producer，再進 state gate 寫入。producer admission／completion 不能持有 state gate，以免 final flush 重新進入造成鎖定問題。舊 cache 缺 title 時仍重新查詢。
- runtime 使用唯一 `PluginOperationDrain`。共享 author／artwork producer 的完整工作與 SauceNao 編碼＋HTTP 都在 drain 範圍內；個別 waiters 不代替 producer 計數。
- tag 字典每個 `(Pixiv 語言, tag)` 只啟動一個 `Lazy` producer，由同一個 drain 覆蓋 HTTP、解析、cache 寫入與 finally 清除。個別 caller 取消只取消 `WaitAsync`；共用 HTTP 使用 runtime shutdown token。清除 in-flight entry 必須比對 operation identity，不能讓舊完成事件移除新請求。
- `DisposeAsync` 把同步的 runtime Dispose 放到 `Task.Run`，不佔用宿主執行緒；等待期限來自 drain 內的 Core `DisposalDeadline`。Dispose 先關閉 admission、取消 runtime token，共用十秒 monotonic deadline。HTTP execution 資源先釋放；逾時仍有 producer 時，cache flush／dispose 延後至最後 producer 結束。關閉後新查詢以 `ObjectDisposedException` 拒絕；重複 Dispose 不重複釋放資源。
- 登入重試的 WebView session 在 drain 的 `disposeExecution` 內以同一個 `DisposalDeadline` 呼叫 `BeginDispose`（先關 page、再釋放 profile lease），其完成 task 交回 drain 等候；建立中途遇到 disposal 的 session 立即拆除。每次登入重試都與 host `Stopping` 連結，`Stopping` 取消時進行中的重試以取消結束（artwork 回 `Failed`），不改寫 cache。
- 呼叫端取消仍向 caller 傳遞。共享 Pixiv producer 的取消保持原本 null 結果語意；SauceNao caller／runtime linked cancellation 向外傳遞。`DisposalCompletion` 僅供內部驗證最終清理，不屬於 SDK。

## 儲存與錯誤不變量

- 儲存檔名與 schema 不變：`authors.json`、`artworks.json`、`tags.json`、（舊）`settings.json`（只讀）、`avatars/{authorId}.{extension}`。author 成功 cache 不自動過期，確認不存在的 negative cache 為 24 小時；schema／transport 錯誤不寫 negative cache。
- artwork wrapper 保留七天 failed-entry TTL；API 無結果不新增負快取。tags、rating、title 缺失與 unsaved promotion 行為不變。
- `tags.json` 以 `Pixiv 語言 + NUL + 原始 tag` 為鍵；成功文章無 TTL，確定的 HTTP 404 負快取三天，傳輸錯誤或 malformed 200 不寫負快取。文章 cache schema `1` 保存 `AliasOf`；舊 schema `0` 可讀但視為 miss 重新抓取。`zh-Hant`／`zh-TW` 對 Pixiv `zh_tw`、簡體對 `zh`，不相互混用。alias 只在文章文字明確宣告「另一種名稱」時成立，不可單靠 parentTag 合併真正的子標籤。
- cache schema 與邏輯 mutation 留在插件。Core 只處理 generation、debounce、atomic write、失敗重試與 disposal；寫入失敗保持 dirty 並從五秒退避到五分鐘。
- 設定值由宿主擁有（`host-settings.json`，secret 由宿主以 DPAPI 保護）。插件宣告三個設定，鍵沿用 1.x 的 JSON 屬性名稱：`destinationFolderName`（Text，預設 `Pixiv`）、`usesRatingFolders`（Boolean，預設 `true`）與 SauceNao API key（Secret，鍵 `sauceNaoApiKey`）。宿主尚無設定檔時，`PixivSettings.ImportLegacy` 以 Core 的 `LegacyPluginSettingsReader` 一次性讀入 1.x `settings.json`（含 DPAPI 欄位）；插件不改寫也不刪除舊檔，所以回退舊版插件仍可用；讀取失敗時宿主記錄、保留舊檔並使用預設值；解密失敗視為未設定且只記錄不含值的警告。1.x 在首次載入時會自行建立預設 `settings.json`，2.0 不再建立。反向搜尋的 key 由插件自己從設定讀取（`IsConfigured` 為 key 非空白），宿主不知道 key 名稱。
- 登入重試規則（`PixivApiClient.FetchJsonAsync`，適用作者資訊、作品資訊、作者作品清單；tag 與 avatar 不重試）：只有匿名回答為「否定」——404、`error=true`（作者另含 schema error）——或 401／403 時，才以同一 URL 經登入 session 重試一次；匿名成功絕不啟動 WebView；5xx／429／逾時等 transport 失敗維持原行為。登入回答由同一 interpreter 解析：非否定即採用；匿名為 401／403 時登入回答一律採用（仍否定則為 `Gone`，仍拒絕則為 `Failed`）；否則保留匿名結果，因此 `Gone` 只在登入回答也是 not-found 時成立。登入回答無法解析時記錄例外類別並保留匿名結果，不把確定的 `Gone` 變成 `Failed`。無 WebView2 時保留匿名結果並以 Info 記錄一次；發現 profile 未登入後，本 session 不再檢查或導覽，直到 Sign in 成功或登入狀態檢查發現已登入（例如在共用 profile 上經 Fanbox 登入）；Sign out 或登入狀態檢查發現未登入後同樣停止。
- 登入狀態只以 `https://www.pixiv.net/` 是否有形如 `<數字>_<其餘>` 的 `PHPSESSID` cookie 判斷；只在記憶體比對，不記錄、不寫入 cookie 名稱以外的任何內容。唯一離開 `PixivWebViewClient` 的片段是 `_` 前的數字帳號 id（`IPixivWebSession.GetSignedInUserIdAsync`），只在記憶體中用來查名稱：不得記錄、放入例外訊息、寫入 cache 或回傳給宿主。登入回答的 schema 錯誤不附回應內容。
- 登入狀態（`IAccountStatus`，slot `account`）：宿主在執行緒池以約 20 秒期限呼叫。流程為 runtime drain producer（連結 shutdown）→ `PixivSignedInFallback.CheckAccountAsync`（連結 `Stopping`，必要時建立 session，不開視窗）→ 已登入時 `PixivFetchCoordinator.LookUpAccountNameAsync`。無 session 工廠、無 WebView2、建立 session 或檢查失敗、`Stopping`／關閉中、已 Dispose 均為 `Unknown`（只記錄例外類別）；呼叫端自己的取消才往外拋。未登入為 `SignedOut` 並設定 `KnownSignedOut`；已登入清除 `KnownSignedOut`。名稱先查記憶體 memo 與唯讀 author cache，否則以 `GetAuthor` 同一個匿名 user endpoint 經共用 rate limiter 查一次（無 transient 重試、無登入重試、8 秒上限）；查不到、逾時或失敗仍為 `SignedIn`，名稱為 null。不寫 author cache、不下載 avatar。
- SauceNao request 仍使用 JPEG、八筆跨資料庫搜尋；完整 Pixiv 結果按最高 similarity 選擇，沒有新增最低門檻。status<0 為無結果；診斷只輸出 status／例外類別，禁止原樣輸出可能反射 key 的 message／request URL。

## 架構決策紀錄

- **ADR-001：保留既有 public API。** public parsers 不是新增公開的實作細節，必須相容；新增元件一律 internal，反射測試檢查 exported types、capability maps 與 parser signatures。
- **ADR-002：刷新以 generation 發佈，不以移除 dictionary key 代表取消。** 原程式的舊 finally 會移除新 producer，且晚到回應能覆寫新 cache／avatar。identity 與 generation 分別保護登記和發佈。
- **ADR-003：runtime 擁有完整 producer。** 只追蹤 caller task 會在 caller 取消後漏掉仍寫 cache 的共享工作。關閉採 source-only drain primitive，provider 的清理與持久化順序仍由本 repo 決定。
- **ADR-004：測試 seam 不改 shipping 形態。** HTTP handler 與 JPEG encoder 可注入；parser 為純函式。NetArchTest 只在測試使用，實際 dependency 規則以 ordinary／static／async 反例自測，禁止用 grep 或行數替代。
- **ADR-005：接受 SDK 1.3.0 作為當時的基線（已由 ADR-007 取代為 SDK 2.0.0）。** 原重構計畫寫 1.0.0，後續 9/23 的未提交變更已將宿主及本插件升至 1.3.0，並加入 tag dictionary；使用者明示保留這些變更。NuGet 版本與 capability gate 改鎖 1.3.0，runtime assembly version 仍為 1.0.0.0；原有 provider ID、public parsers、設定及 cache 不改，新增 `ITagDictionaryProvider`／`tags.json` 以獨立案例驗證。
- **ADR-006：tag 查詢是共享 producer，不是 caller task。** 接入 1.3 capability 後發現 caller 取消會使 runtime drain 先歸零，但不帶 caller token 的 tag HTTP 仍在工作；新回歸測試先重現 disposal 過早完成。現由字典把完整 fetch 登記到 runtime drain，並用 shutdown token 取消共用請求；`Lazy` 避免併發 factory 多發請求，operation identity 保護 in-flight 清理。
- **ADR-007：遷移到宿主的 ADR-005 插件平台（SDK 2.0／Core 1.0）。** 單一入口類別改為註冊五個能力物件（皆是同一個實例），不保留 1.x 轉接層；`FetchArtworkInfoAsync` 與 `RefreshArtworkAsync` 合併成 `FetchAsync(options)`，`Found`／`Gone`／`Failed` 沿用 1.x refresh 路徑已確立的區分；SauceNao key 改由插件讀設定；`PluginCommon` 原始碼套件改為引用 Core 組件。使用者資料的鍵（`ProviderId`、資料夾與 sidecar 命名、cache 檔名與 schema、設定屬性名稱）一律不變。架構測試因此改動：能力與 public 方法清單改為 2.0 的精確清單、SDK／Core 參考版本改鎖 `2.0.0.0`／`1.0.0.0`、原「PluginCommon 原始碼不得依賴 SDK」改成「Core 只被參照、不被編入，且任何型別不得依賴 WebView」、`IPluginHost` 的禁止依賴改為 `IPluginContext`；沒有刪除或放寬任何既有依賴規則。
- **ADR-008：M3 登入重試走 `account` browser profile，而非保存 cookie。** pixiv 對匿名訪客隱藏 R-18／限登入作品。插件不自行保存或轉送 cookie，而是在宿主借出的 `account` profile（預設 `pixiv-account`，與 Fanbox 共用）內，以 Core `WebViewPage` 對同一 URL 重新 GET，回應交回原本的 interpreter，解析只有一處。WebView 依賴限定在 `PixivWebViewClient`，經 `IPixivWebSession`／`IPixivSignedInFetcher` 兩個 internal 介面隔離，離線測試以 fake session 取代。架構測試因此改動：型別清單加入五個新型別；「沒有型別依賴 WebView」改為「只有 `PixivWebViewClient` 依賴 `SceneGallery.PluginCore.WebView`」並正向斷言它確實依賴；transport／解析／持久化層另外禁止依賴 `PixivSignedInFallback`、`PixivWebViewClient`、`SceneGallery.PluginCore.WebView` 與 `Microsoft.Web.WebView2`；新增「登入重試只經其 session 介面接觸瀏覽器」。`Verify-Plugin.ps1` 的 `browserProfiles` 檢查由「必須為空」改為比照 Fanbox 的單一 profile 檢查（且要求無 `legacyFolder`）。
- **ADR-009：SDK 2.1 登入狀態由 session 擁有者回答，名稱走匿名 endpoint。** 宿主的設定對話框需要知道 `account` slot 是否登入。判斷沿用登入重試的同一個 `PHPSESSID` 規則，由擁有 session 的 `PixivSignedInFallback` 執行，因此狀態檢查同時修正 `KnownSignedOut`（解決經共用 profile 在 Fanbox 登入後本插件仍停用登入重試的已知限制）。名稱查詢需要帳號 id；只把 cookie 的數字 id 交出 `PixivWebViewClient`，經匿名 user endpoint 查詢，不另開 WebView 導覽，也不寫 cache，以免 id 落地。入口直接實作 `IAccountStatus`（與其他能力同一實例），沒有新增型別；架構測試因此只在能力清單加 `IAccountStatus`、public 方法加 `GetStatusAsync`／`get_Slot`，SDK 參考版本仍鎖 `2.0.0.0`；`Verify-Plugin.ps1` 只把 SDK 套件版本與 `requires.sdk` 改為 `2.1.0`／`2.1`，沒有放寬其他檢查。
