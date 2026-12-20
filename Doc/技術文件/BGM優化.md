# BGM 優化與手機端自動化部署方案評估

最後更新：2026-12-20

這份文件整理目前「最高權限專用背景音樂（BGM）」在手機裝置貼入 YouTube 公開連結時無法匯入的問題根因、既有與不建議採行路線的限制說明，以及可長期穩定運作的替代架構方案比較，供後續決策與實作參考。

---

## 1. 問題現象與既有架構

### 1.1 使用者需求與目前操作流程

原本設計「從公開貼文連結匯入音訊」的目標，是讓最高權限使用者在手機裝置上只需要貼上影片或貼文連結，就能在背景自動化完成轉檔並部署至私有 Storage，讓各裝置登入後一鍵播放無畫面純音訊 BGM。

現行實作分散在以下檔案：

| 元件 | 檔案位置 | 角色 |
|---|---|---|
| 資料表與 Storage | `db/070_admin_bgm.sql`、`db/071_admin_bgm_import.sql` | 單列設定表 `public.admin_bgm`（`id = 1`）、私有 bucket `admin-bgm`（上限 20 MiB），以及匯入佇列欄位（`import_id`、`import_url`、`import_status` 等） |
| 網站介面與播放控制 | `src/Invest.Web/Infrastructure/StaticSite/Assets/index.html`、`site.js` | `#admin-bgm-panel` 面板提供手動上傳（上限 20 MB，格式為 `mp3`/`m4a`/`mp4`/`aac`/`wav`/`ogg`/`webm`）與連結匯入表單（`submitAdminBgmImport`），每 15 秒輪詢進度（`pollAdminBgmImport`），並透過 `<audio id="admin-bgm-player">` 播放從私有 Storage 下載的 Blob URL |
| 即時派工函式 | `supabase/functions/admin-bgm-dispatch/index.js` | 驗證最高權限 JWT 與工作階段版本後，確認 `admin_bgm` 仍為該筆 `pending` 工作，即以 `GH_ACTIONS_PAT` 觸發 GitHub Actions |
| 背景轉檔與切換 | `.github/workflows/admin-bgm-import.yml`、`scripts/admin_bgm_import.py` | 透過 `admin-bgm-dispatch` 即時啟動或每 5 分鐘排程檢查，在 `ubuntu-latest` runner 上以 `yt-dlp`＋`ffprobe`＋`ffmpeg` 擷取來源（上限 15 分鐘／100 MB），轉成 128k MP3（上限 20 MB）上傳並驗證後原子切換 `audio_path` |

### 1.2 實測問題與證據

使用者在手機端將 YouTube MV 連結（`https://www.youtube.com/watch?v=V2V9-9VhYJo`）貼入 BGM 匯入欄位送出後，前端顯示：

> 匯入失敗：來源影片無法擷取、無法公開讀取，或超過 15 分鐘 / 100 MB。原音檔未更動。

比對 GitHub Actions 實際執行日誌與公開端點實測結果：

1. **GitHub runner 兩版 `yt-dlp` 均被 YouTube 擋下**
   - `main` 分支（run `50614733338`，使用 `yt-dlp[default]==2026.08.19`）探測 `V2V9-9VhYJo` 失敗。
   - `codex/bgm-youtube-import` 分支（run `50614865223`，升級至 `yt-dlp[default]==2026.12.12` 並加上 `--js-runtimes node`）探測同一連結仍然失敗。
   - 兩次日誌皆出現同一錯誤訊息：
     `ERROR: [youtube] V2V9-9VhYJo: Sign in to confirm you’re not a bot.`
2. **Instagram / Threads 與手動上傳功能本身正常**
   - 過去已驗證成功匯入 Instagram Reel（`Video by feelpinstyle.mp3`，467,421 bytes，run `39574829151`）與 Threads 短連結（468,261 bytes，run `39567854213`），代表整個 `admin_bgm` → Edge Function → Actions → Storage 切換管線本身正常。
3. **目標 YouTube 連結本身支援官方嵌入**
   - 實測呼叫 YouTube 官方公開 oEmbed 端點 `https://www.youtube.com/oembed?url=https://www.youtube.com/watch?v=V2V9-9VhYJo&format=json`，回傳 `HTTP/2 200`，標題為 `ILLIT (아일릿) '체포하겠어 (You’re Under Arrest)' Official MV`（`HYBE LABELS`），並回傳官方 `https://www.youtube.com/embed/V2V9-9VhYJo` 嵌入資訊。
   - `index.html` 目前沒有設定阻擋 `youtube.com` iframe 的 `Content-Security-Policy`。
4. **手機手動上傳目前的體驗缺口**
   - 手機端現行 `<input type="file" id="admin-bgm-file">` 只接受 `.mp3`、`.m4a`、`.mp4`、`.aac`、`.wav`、`.ogg`、`.webm` 且上限 20 MB，不接受 iPhone 常見的 `.mov` 螢幕錄影／影片檔，也缺乏自動抽音軌與壓縮成 MP3 的流程。

---

## 2. 根因與「不可能三角」

問題核心不在於 `yt-dlp` 版本太舊或 Actions 寫法有誤，而是現行設計要求同時滿足三個彼此衝突的條件：

1. **條件 A（來源零準備）**：來源直接是 YouTube 流行歌或官方 MV 網址，不需預先準備音檔。
2. **條件 B（手機全自動）**：在手機端只貼一個連結，背景自動完成部署並同步到所有裝置。
3. **條件 C（私有純音訊 MP3）**：將擷取轉檔後的 MP3 存進 Supabase 私有 Storage，在站內用 `<audio>` 做無畫面純音訊播放。

YouTube 官方 API 並未提供第三方影片的背景音軌下載功能，且 [YouTube 開發者政策與服務條款](https://developers.google.com/youtube/terms/developer-policies) 禁止未經授權下載影片音軌；同時 YouTube 對非官方擷取工具實施反機器人與登入驗證（以及動態調整串流簽章與 PO Token／SABR 機制）。因此，**目前沒有任何合規且長期穩定的架構能同時滿足 A＋B＋C**。

---

## 3. 為什麼不採行「繞過驗證／搬遷擷取節點」類方案

針對「把原本的 `yt-dlp` 抓檔流程換個環境執行」的幾種常見想法，經評估後均**不可行且不應實作**：

| 嘗試做法 | 工程穩定度問題 | 合規與帳號／環境風險 |
|---|---|---|
| **1. 搬到自家 Mac／公司 Windows 常駐 Worker 執行 `yt-dlp`** | 雖可暫時避開 GitHub 機房 IP，但仍依賴電腦常駐開機；且 YouTube 持續更新串流協議與驗證規則，`yt-dlp` 仍會週期性失效，住宅或公司 IP 一旦觸發風控同樣跳出登入驗證。 | 本質是利用非機房 IP 繞過 YouTube 的反機器人驗證與下載限制，違反 YouTube 服務條款；若跑在公司電腦上還會帶來額外的公司網路與資安合規風險。 |
| **2. 換成其他雲端主機（AWS / GCP / VPS / Cloudflare）跑 `yt-dlp`** | YouTube 針對各家公有雲機房 IP 網段皆有嚴格識別，換機房同樣很快遇到 `Sign in to confirm you're not a bot`。 | 同樣違反 YouTube 服務條款並繞過反自動化機制。 |
| **3. 把個人瀏覽器 Cookies 放進 GitHub Secrets 供 `yt-dlp` 使用** | YouTube 會偵測跨 IP 異常並快速輪換／作廢 Cookie；每次失效都要回到電腦重新匯出更新 Secret，手機端完全無法自救。 | 屬於繞過登入驗證，且可能觸發個人 Google 帳號風控或停權。 |
| **4. 串接第三方 YouTube 轉 MP3 API（公開 Cobalt 實例或商業抓取站）** | 外部公開實例極常因 YouTube 封鎖而中斷支援或限流，無法作為長期正式依賴。 | 同樣涉及未授權下載，且多一層外部服務穩定性與資安風險。 |

---

## 4. 合規且可長期穩定的可行方案

要徹底擺脫反爬蟲與擷取失效的循環，必須依實際使用優先順序放掉第 2 節「不可能三角」中的其中一角。以下列出所有可考慮的替代方案：

### 方案 A：官方音樂串流 SDK（保留「貼連結秒部署」＋「無畫面純音訊」，放棄存私有 MP3）

- **代表技術**：**Spotify Web Playback SDK** 或 **Apple MusicKit JS**。
- **運作方式**：
  1. 手機從 Spotify 或 Apple Music 複製歌曲分享連結，貼入網站 BGM 面板送出，寫入 `admin_bgm` 即刻完成跨裝置部署（不經過 GitHub Actions、零 Storage 流量與佔用、永不被反爬阻擋）。
  2. 網站透過官方 SDK 直接播放純音訊串流，無須顯示任何影片畫面；站內切換盤中／盤後／資產／族群頁籤不中斷。
- **前提與限制**：
  - **Spotify Web Playback SDK**：建立開發者 App 免費，但播放裝置須登入有效的 **Spotify Premium** 帳號；且 iOS Safari 對 SDK 的音訊解鎖（`player.activateElement()`）及切背景斷線後的重連較挑剔，實作後須以 iPhone Safari 實機驗證。
  - **Apple MusicKit JS**：iOS Safari 原生支援 FairPlay DRM 相容度較佳，但須具備 **Apple Developer 帳號（年費 99 美元）** 簽發 ES256 Developer Token、設定網域白名單，且播放端須登入有 **Apple Music 訂閱** 的帳號（否則會被降為 30 秒試聽）。
  - 兩者皆受 DRM 與瀏覽器背景政策限制：無法「下載 MP3 永久保存」，且手機鎖屏或切換到其他 App 時仍會暫停播放。

### 方案 B：自有雲端「監控資料夾」自動轉檔部署（保留「純 `<audio>` 私有 MP3」＋「全自動管線」，放棄直接貼 YouTube 網址）

- **運作方式**：
  1. 在既有工作流架構下（GitHub Actions 搭配 Google Drive API，或自家 Mac／Windows 常駐 Worker 監控 iCloud Drive／Google Drive 指定資料夾），監控專屬 BGM 資料夾或讀取使用者貼上的雲端分享連結。
  2. 使用者從手機把**自己合法取得或購買的音檔／影片檔**丟進該資料夾（不經 Safari 表單上傳大檔）。
  3. 背景自動偵測新檔、以 `ffmpeg` 轉成 128k MP3（檢查 ≤ 15 分鐘、≤ 20 MB）、上傳 Supabase 私有 `admin-bgm` bucket 並原子切換 `admin_bgm`，同時清除舊檔。
- **優點與限制**：
  - **優點**：完全保留目前「無畫面純 `<audio>` 播放」、「可下載永久保存」、「單曲循環」與零封鎖風險。
  - **限制**：無法直接貼 YouTube MV 網址，需由使用者自行透過合法管道取得音檔或影片檔放入雲端資料夾。

### 方案 C：YouTube 官方 IFrame 嵌入式播放（保留「手機貼 YouTube 網址」，放棄無畫面純音訊與 MP3 存檔）

- **代表技術**：**YouTube IFrame Player API**（與現有私有 Storage 音檔模式雙軌並存）。
- **運作方式**：
  1. `admin_bgm` 擴充模式欄位（例如 `playback_mode` 區分 `'audio'` 與 `'youtube'`），不覆蓋現有私有 MP3。
  2. 手機貼上 YouTube 連結時，前端解析 11 碼 `videoId` 並呼叫 YouTube 官方 oEmbed 驗證可嵌入與取得歌名，直接寫入資料庫（不進 Actions、不下載、不轉檔）。
  3. 按下「播放」時以符合政策的迷你浮動視窗播放（帶 `playsinline=1`、`loop=1`、`referrerpolicy="strict-origin-when-cross-origin"`）。
- **優點與限制**：
  - **優點**：手機照貼原本的 YouTube 連結、秒生效、100% 合規、保留現有 IG／Threads 與手動音檔功能。
  - **限制**：依 YouTube 開發者政策，播放器**必須可見且尺寸至少 `200×200px`**（不可隱藏作純背景音訊），在手機小螢幕會佔用一角；可能出現 YouTube 廣告；少數版權影片即使 oEmbed 回 200，實播時仍可能因地區／網域嵌入限制回傳 Error 101/150；手機鎖屏／切 App 會暫停；無 MP3 永久下載檔。

### 方案 D：強化手機手動上傳轉檔（作為方案 B/C 的補強）

- 擴大面板檔案選擇器接受 `.mov` 等手機影片檔與較大檔案，若為非瀏覽器相容音訊或超過 20 MB，先暫存或交由背景 `ffmpeg` 抽音軌壓縮成 128k MP3 後再切換並清理暫存。
- 僅解決「手機上已經有合法影片／錄音檔」時的轉檔問題，不能用來匯入 YouTube 連結。

### 方案 E：網站僅保留歌曲來源連結紀錄，實際播歌交由手機原生音樂 App

- 網站只保存歌名與來源連結，使用者在手機背景用 YouTube Premium、Spotify 或 Apple Music App 播歌。
- **優點**：零開發、唯一能在手機鎖屏與切換 App 時完全不中斷播歌的做法。
- **限制**：失去「打開網站直接在站內播放共用 BGM」的功能。

---

## 5. 各方案比較總表

| 方案 | 手機操作體驗 | 播放形式 | 支援直接貼 YouTube MV | 是否產出私有 MP3／可永久下載 | 手機切 App／鎖屏續播 | 額外成本或前置條件 |
|---|---|---|---|---|---|---|
| **方案 A1：Spotify Web Playback SDK** | 貼 Spotify 連結（秒切換） | 無畫面純音訊 | 否（改貼 Spotify 連結） | 否 | 否 | 需 Spotify Premium；iOS Safari 穩定度須實測 |
| **方案 A2：Apple MusicKit JS** | 貼 Apple Music 連結（秒切換） | 無畫面純音訊 | 否（改貼 Apple Music 連結） | 否 | 否 | 需 Apple Music 訂閱＋Apple Developer（99 美元／年） |
| **方案 B：自有雲端資料夾自動轉檔部署** | 丟檔進 Drive／iCloud（背景自動轉檔部署） | 無畫面純 `<audio>` | 否（須自有合法音檔／影片） | **是** | 否（iOS 背景播放視系統而定，切 App 常暫停） | 需設定 Drive Service Account 或本機資料夾監控 |
| **方案 C：YouTube 官方 IFrame 雙軌並存** | 貼 YouTube 連結（秒切換） | 可見迷你浮動視窗（≥ 200×200px） | **是** | 否（但保留舊 MP3 雙軌） | 否 | 播放器須佔畫面一角；須實測 `V2V9-9VhYJo` 在正式網域可播 |
| **方案 D：手機上傳 `.mov`/`.mp4` 背景抽音軌** | 手機選檔上傳（背景轉 MP3） | 無畫面純 `<audio>` | 否 | **是** | 否 | 須先自行取得檔案；僅作補強 |
| **方案 E：網站記連結＋原生 App 播歌** | 點外部連結跳原生 App | 原生 App 播放 | 依原生 App | 否 | **是** | 無站內整合播放 |
| *（不採行）自架 Worker 跑 `yt-dlp` 抓 YouTube* | — | — | — | — | — | 違反服務條款且繞過反機器人驗證；協議改版仍會反覆失效 |

---

## 6. 現況與待決策事項

1. **目前狀態**：正式環境的 YouTube 連結匯入仍受限於 YouTube 反機器人登入驗證而失敗；IG／Threads 匯入與既有私有音檔播放維持原狀，尚未修改正式程式或工作流程。
2. **後續決定方向**：
   - 若要保留「**手機貼連結＋無畫面純音訊**」，且已有 **Spotify Premium** 或 **Apple Music 訂閱／Apple Developer 帳號** → 評估往 **方案 A** 實作。
   - 若堅持保留「**無畫面純 `<audio>`＋私有 MP3 永久保存＋全自動部署**」 → 評估往 **方案 B**（自有雲端資料夾／直連自動轉檔）實作，並明確從 YouTube 連結匯入退場（或搭配方案 C）。
   - 若堅持「**手機直接貼原本的 YouTube 連結、不花訂閱費**」 → 只能採 **方案 C**（YouTube 官方 IFrame 可見迷你播放器）。
