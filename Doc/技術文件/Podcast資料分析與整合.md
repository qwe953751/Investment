# Podcast／NotebookLM 資料整合與筆記 UI 討論報告

**報告日期：** 2026-09-04

**專案：** [qwe953751/Investment](https://github.com/qwe953751/Investment/tree/main)

**現行網站：** [frank-invest.github.io/admin888](https://frank-invest.github.io/admin888/)

**文件目的：** 整理本次聊天的需求演變、已確認方向、技術研究、UI 決策、未決事項與後續實作順序，供下一次討論與開發直接延續。

---

## 一、執行摘要

目前使用者已完成：

```text
NotebookLM／Podcast 音檔分析
  → 透過對話整理出投資結論
```

接下來要解決的不是再次分析音檔，而是把已產生的結論轉成可長期使用的資料：

```text
分析結論
  → 結構化研究文件
  → 驗證與人工核准
  → 資料庫持久化
  → 網站「筆記 > 股癌」
  → 與族群、題材、個股及熱度資料交叉顯示
```

本次討論形成的核心結論如下：

1. UI 不新增最上層「研究」頁籤，保留既有「筆記」主頁籤。
2. 第一版直接新增第二層子頁籤：`我的筆記｜股癌`。
3. 「股癌」是導覽分類；底層資料不可直接混入目前的通用 `notes` 資料表。
4. NotebookLM 個人版不應依靠瀏覽器自動化作正式串接。自動化主線建議為 `GitHub Actions → Gemini API → JSON Schema 驗證 → Database`。
5. Claude Code 與 Codex 只需擇一作為開發／例外處理代理，不應同時成為核心資料管線的必要依賴。
6. Podcast 內容第一階段只作為研究脈絡，不改變目前族群熱度排行；研究權重維持 `0`。
7. 本次已將確認過的 UI 方案 E 接入正式「筆記／股癌」子頁籤；目前版本已移除股癌硬編碼示意資料，來源可透過 Supabase 新增、編輯、移除。2026-12-20 已新增最高權限專用的 `podcast-youtube-analyze` Supabase Edge Function，可在匯入表單貼上公開 YouTube 連結呼叫 Gemini API 自動填寫時間、集數、深度解析報告與預覽欄位，經人工確認後寫入 `podcast_sources`；同日並新增「筆記 > 股癌 Prompt」子頁籤與 `db/079_podcast_prompts.sql`（`podcast_prompts` 表），供跨裝置檢視與最高權限自訂 AI 自動填寫所使用的分析 Prompt。
8. Podcast／YouTube AI 自動填寫同時支援公開 YouTube 連結與 Apple Podcast 單集連結（`podcasts.apple.com` 含 `?i=`）。Apple Podcast 透過 iTunes Lookup API 解析單集時間、集數與公開音檔 URL（含防 SSRF 檢查），以 `ReadableStream` 串流直傳 Gemini File API 並在 `finally` 自動刪除暫存檔；YouTube 採低幀率低解析取樣（`fps: 0.05`、`MEDIA_RESOLUTION_LOW`，移除先前漏 `mimeType` 必回 400 的逐字稿內容層），必要時退回基本影片輸入。整體分析預算控制在 115 秒（確保 2 分鐘內完成），採 Helium 優先的階梯式策略：首選同世代衍生的高吞吐 `gemini-4-helium`（Medium → Low），遇瞬間 503 退避切換 `gemini-helium`（Low）與 `gemini-4-helium`（Low）重試；只用 Helium 系列，全部失敗就回報錯誤（`gemini-4-hydrogen` 備援因分析品質不符需求，已於 2026-12-24 移除），並附帶單行 Markdown 換行還原防呆。匯入表單開啟、編輯或分析中時，每 10 分鐘的網站版本檢查會延後，直到下一次檢查時表單已關閉。
9. 「股癌」底下包含「研究總覽」及「股癌 Prompt」。Prompt 網址使用 `?view=notes&notesTab=gooaye&podcastSection=prompt`，早期 `notesTab=gooaye-prompt` 的書籤也會開啟相同子頁。

目前 UI 階段的交付邊界：使用者只需輸入時間、集數與 Gemini Notebook 逐字稿分析；其餘族群、標的、市場內容、觀點與追蹤欄位由內容解析建立可編輯預覽。來源資料寫入 `db/039_podcast_sources.sql` 對應的 Supabase 表，清除網站資料或更換裝置後仍可讀到同一份來源；分析仍是前端解析預覽，不代表 Gemini/API 已自動產出。

---

## 二、討論脈絡與需求演變

|階段|使用者需求或回饋|形成的結果|
|---|---|---|
|1. 完整架構規劃|檢視 GitHub 專案與網站，規劃 Podcast 結論到資料庫、筆記與族群指標的完整流程|完成現況盤點、資料契約、持久化、靜態輸出及指標整合草案|
|2. UI 方向修正|指出先前網站 UI 呈現方式不是想要的|原本「新增頂層研究頁」的 UI 建議失效，待重新討論|
|3. NotebookLM 串接問題|詢問 GitHub Actions、Claude、Codex 如何串 Gemini NotebookLM|研究結論為：個人版 NotebookLM 缺少適合作正式管線的公開 API，建議改用 Gemini API|
|4. 回到 UI 討論|指定 UI 應放在「筆記」底下，並增加子頁籤，例如股癌|重新設計三種資訊架構並建立互動比較稿|
|5. UI 收斂|以現階段需求及最少操作為優先|推薦 `筆記 > 我的筆記｜股癌`，暫不增加「研究筆記」中介層|

### 已被取代的舊決策

先前完整架構方案曾建議新增最上層「研究」頁籤。這部分已被本次 UI 討論明確取代。

目前應以以下方向為準：

```text
主頁籤：盤中｜盤後｜族群｜自訂｜資產｜筆記

筆記子頁籤：我的筆記｜股癌
```

其餘資料契約、研究資料獨立持久化、權限及熱度整合原則仍可沿用。

---

## 三、既有網站與筆記功能現況

### 3.1 網站架構

目前 `/admin888/` 是由 .NET 專案匯出的靜態 HTML／JavaScript 網站，主要前端檔案為：

- `src/Invest.Web/Infrastructure/StaticSite/Assets/index.html`
- `src/Invest.Web/Infrastructure/StaticSite/Assets/site.js`
- `src/Invest.Web/Infrastructure/StaticSite/Assets/site.css`

前端以 query string 控制畫面狀態，例如 `view=notes`，資料來源則包含靜態 JSON、Supabase view 與盤中快照。

### 3.2 現有「我的筆記」

目前筆記頁已具備：

- 新增、編輯與刪除筆記。
- 類型：全部、功能、Bug、待驗證。
- 狀態：全部、待處理、處理中、待確認、已完成。
- 標題與內容搜尋。
- 圖片附件。
- 左側清單、右側編輯器。
- Supabase 持久化與每 60 秒重新讀取。

這套功能的實際語意比較接近開發工作、Bug 與驗證事項管理，不是結構化的投資研究資料。

### 3.3 關鍵資料邊界

即使「股癌」在 UI 上放進「筆記」，底層仍不應直接沿用目前的 `notes` 表，原因包括：

- 現有 `notes` 欄位無法完整表達來源、節目、集數、發布日期與版本。
- 無法表達一項結論所關聯的股票、族群、立場、重要性與證據。
- 一般筆記的編輯權限與未來會影響投資判斷的研究資料，安全等級不同。
- Podcast 結論需要保留原始分析與人工補充的界線。

因此正確原則是：

> 導覽上歸在「筆記」，資料模型上仍是獨立的研究資料。

---

## 四、目前確認的 UI 資訊架構

### 4.1 第一版導覽

```text
筆記
├─ 我的筆記
│  └─ 沿用現有功能、Bug、待驗證與處理狀態
└─ 股癌
   ├─ 集數清單
   ├─ 研究內容
   └─ 我的補充／待追蹤
```

選擇直接顯示「股癌」的理由：

- 完全符合使用者指定的子頁籤呈現方式。
- 現階段只有少數來源，不需要先增加「研究筆記」中介頁。
- 從筆記進入股癌只需要一次點擊。
- 未來仍可由資料中的 `source_slug` 支援其他 Podcast，不必現在先把 UI 複雜化。

### 4.2 來源增加時的擴充規則

|來源數量|建議呈現|
|---:|---|
|1–4 個|直接顯示來源子頁籤，例如 `我的筆記｜股癌｜其他節目`|
|5–8 個|保留常用來源，其餘收入 `更多 ▾`|
|8 個以上且需要跨來源研究|再評估「Podcast 資料庫」或來源選擇器|

目前不要先為尚未出現的來源增加多層導覽。

### 4.3 第二層頁籤的視覺層級

最上層網站導覽維持既有樣式，不因股癌頁面改動。只有「筆記」子頁籤調整為與附件一致的淺色圓角分段式切換；選取項目使用白底與細邊框，未選取項目留在同一個淺色外框內：

```text
[盤中] [盤後] [族群] [自訂] [資產] [筆記]    ← 主導覽膠囊

[我的筆記] [股癌]                                  ← 子頁籤分段切換
```

### 4.4 股癌列表頁

方案 E 的正式頁面按「先看全局、再回到來源」排列：

- 頂端為「跨集宏觀結論」與「觀點分布」，用來讀取跨集研究脈絡與權重概念。宏觀結論取最近 6 集各自的第一個關鍵觀點（附集數連結）；觀點分布含偏多、中性、偏空、待驗證四類。
- 中段為「研究概念」、「市場情境」、「待驗證與追蹤」三欄，將宏觀結論拆成可追查的研究面向。三欄等高，高度由研究概念決定；市場情境（全部集數）與待驗證（最近 6 集、依集數分組）在欄內捲動，避免單一欄撐高整列。研究概念含「跨集主要論點」。
- 早期匯入的標題／市場情境只剩小標題時，畫面改顯示原文內文（`podcastPreviewDisplayText`／`podcastPreviewSectionText`），不改寫資料。
- 下方為「集數演進」，使用左側日期／集數節點與垂直連線排列逐集白色內容卡；每一集保留發布日期、集數、核心議題、標籤、結論／待追蹤數量與 `閱讀` 按鈕。
- `＋ 多筆匯入` 放在「集數演進」標題列；匯入面板在按鈕附近展開並於面板內捲動，編輯面板也在該區域開啟。
- 時間軸節點提供 `編輯`、`刪除`，不另做一個需要上下跳轉的來源管理列表。

目前實作已收斂為來源優先：沒有匯入資料時不顯示任何假集數或假分析；匯入面板的「預覽產出」只建立可編輯草稿，按下保存後透過既有 Podcast 來源資料流程寫入 Supabase，分析欄位仍由內容解析產生預覽。

### 4.5 單集閱讀頁

內容建議固定按以下順序呈現：

1. 來源、集數、節目發布日期。
2. 標題。
3. 一句話結論。
4. 核心觀點。
5. 關聯族群與個股。
6. 催化事件。
7. 風險與反方觀點。
8. 待驗證事項。
9. 我的補充。
10. 查看原始分析／加入待追蹤。

### 4.6 原始分析與個人補充

UI 必須明確分開：

- **原始分析：** NotebookLM／Gemini 產出並經確認的版本，發布後唯讀。
- **我的補充：** 使用者後續新增的判斷、追蹤結果與修正，不覆蓋原始分析。

這個區分可避免日後無法判斷某句話究竟來自節目、模型摘要或使用者自己的判斷。

### 4.7 網址與返回狀態

建議延續現有 query string 路由：

```text
?view=notes&notesTab=my
?view=notes&notesTab=gooaye
?view=notes&notesTab=gooaye&episode=<episode-id>
```

重新整理、分享網址及瀏覽器返回時，都能保留目前的子頁籤與單集。

### 4.8 手機版

- 子頁籤維持單排；來源變多時可左右滑動。
- 集數卡片改為單欄。
- 點擊閱讀後進入全頁內容，提供「返回股癌」。
- 不在窄螢幕強塞左右雙欄。
- 搜尋與篩選上下排列。

---

## 五、目前比較中的 D＋E 融合 UI 方案

|方案|閱讀結構|適合情境|目前定位|
|---|---|---|---|
|A. 寬版研究儀表板|研究分析與來源管理側欄，右側放時效、族群與市場內容|來源逐步增加、需要管理入口|保留為基準方案|
|B. 宏觀導讀卡片|跨集宏觀結論 → 焦點研究／研究概念 → 市場情境／待驗證 → 集數索引|先讀全局，再用卡片分區理解研究脈絡|D＋E 融合候選|
|C. 三欄研究總覽|跨集宏觀結論 → 研究概念主卡 ↔ 市場情境／待驗證 → 集數證據鏈|由研究概念出發，逐項回到來源證據|D＋E 融合候選|
|D. 時間軸研究室|跨集宏觀結論 → 概念／待驗證快照 → 依日期演進；節點可編輯／刪除，頁首可多筆匯入|回顧觀點變化，同時維護 Podcast 來源|D＋E 融合候選|
|E. 宏觀三欄＋集數演進|附件風格：跨集宏觀結論／權重分布 → 研究概念／市場情境／待驗證三欄 → 使用 D 式垂直節點卡片的可管理集數演進；移除四格摘要統計，匯入表單貼近時間軸按鈕浮出|從宏觀判斷一路追到每集原始分析|已選定，正式套用於「筆記 > 股癌」|

本機仍保留 `preview=podcast-notes-v1&variant=` 供比較 A～E；正式網址不顯示原型切換器，且只有
`?view=notes&notesTab=gooaye` 使用方案 E。「我的筆記」仍走既有版面；E 的多筆匯入、編輯與刪除
都沿用目前 Podcast 來源資料流程，浮動面板在時間軸區域內自行滾動。

---

## 六、結構化資料與持久化方向

以下為先前架構研究形成的建議，目前尚未正式實作。

### 6.1 輸入資料

將每一集整理結果輸出成版本化 `research-note.v1.json`，主要包含：

- `source.slug`、`source.name`、`source.kind`
- `episode.key`、標題、發布時間、來源網址
- 分析工具、分析時間、摘要、人工核准狀態
- 多項獨立 claim
- 每項 claim 的類型、立場、確定程度、重要性與時間範圍
- 關聯 ticker、topic 與 direct／indirect／mentioned 關係
- 可選的時間碼與短證據摘錄

### 6.2 資料庫

第一版建議新增獨立的 `research_notes` revision 文件表，不先拆成大量關聯表。核心欄位包括：

- `source_slug`
- `episode_key`
- `revision`
- `title`
- `published_at`
- `source_url`
- `document jsonb`
- `document_hash`
- `status`
- `imported_at`

重要原則：

- 相同文件重複匯入不能產生重複資料。
- 修正版新增 revision，不覆蓋舊版。
- ticker 或 topic 無法唯一對應時，阻擋寫入並要求人工處理。
- 不對匿名前端開放研究資料寫入權限。
- 不保存完整音檔或完整逐字稿，只保留必要的可追溯資訊。

### 6.3 網站讀取

不必新增常駐後端 API。可沿用既有靜態匯出流程，由 C# 從資料庫讀取最新已發布版本，產生：

```text
data/research.json
```

前端只負責呈現、篩選與依 ID 交叉連結，不在 JavaScript 內重新判讀研究內容或計算投資分數。

---

## 七、GitHub Actions／Claude／Codex／Gemini NotebookLM 串接結論

### 7.1 建議的正式主線

```text
Podcast 音檔或來源
  → GitHub Actions
  → Gemini API 音訊理解
  → 按 JSON Schema 產生結構化結果
  → 程式驗證
  → 人工核准
  → Supabase
  → 靜態網站匯出
```

### 7.2 各工具的合理角色

|工具|建議角色|
|---|---|
|GitHub Actions|排程、接收輸入、執行驗證、匯入、發布與保存失敗紀錄|
|Gemini API|音訊理解與結構化輸出，是主要模型處理層|
|NotebookLM／Gemini Notebook|適合人工研究與探索；個人版不作正式 API 依賴|
|Codex|修改程式、建立 schema／測試、排查失敗，或作可選的非互動代理|
|Claude Code|可扮演與 Codex相同的可選代理角色，但不需兩者同時存在於正式流程|

### 7.3 不建議的方案

不建議用 GitHub Actions、Codex 或 Claude 去操作個人版 NotebookLM 網頁介面，原因包括：

- UI、登入流程與內部端點容易改變。
- 可能遇到驗證、速率限制與無法觀測的失敗。
- Notebook 對話結果難以穩定限制成固定資料契約。
- 長期維護成本會高於直接使用 Gemini API。

若未來 Google 提供正式且支援聊天／查詢的 Notebook API，再重新評估直接串接。

---

## 八、與族群／題材／熱度指標的整合原則

### 8.1 第一階段：只顯示脈絡

Podcast 研究先提供：

- 某族群近期有幾項研究結論。
- 最新研究日期。
- 相關集數與一句話結論。
- 關聯個股。
- 待驗證事件。
- 從股癌內容跳回族群頁，或從族群頁跳回相關研究。

第一階段不得：

- 因 Podcast 提到某公司，就修改 Topic membership。
- 把 Podcast 結論寫入代表 MOPS 官方資訊的 `material_events`。
- 直接改變盤中或盤後族群熱度。
- 把節目觀點呈現成網站買賣訊號。

### 8.2 現行熱度保持不變

現有新聞權重實際為 0，綜合熱度約為：

\[
M = 0.705882F + 0.294118B
\]

其中 `F` 為資金熱度，`B` 為廣度。第一版研究權重 `w_R=0`，不改現有排行。

### 8.3 後續才評估研究注意力

至少累積約 20–30 集或六個月資料後，才能評估獨立的 Research Attention 指標。即使建立，也應先獨立呈現並進行去重、來源偏差、族群大小偏差與時間衰減校正，不應直接覆蓋既有 `CompositeScore`。

---

## 九、建議實作順序

### Phase 0：確認 UI

- 確認採用 `我的筆記｜股癌`。
- 確認卡片欄位與單集內容順序。
- 確認手機閱讀流程。

### Phase 1：建立不連資料庫的正式 UI

- 加入筆記子頁籤狀態。
- 將現有筆記完整放進「我的筆記」。
- 建立股癌列表、閱讀頁、空狀態、載入失敗與手機版。
- 使用固定示意 JSON 驗證操作。

### Phase 2：建立研究資料契約與匯入器

- 定義 `research-note.v1`。
- 驗證必要欄位、enum、股票與族群對應。
- 先提供 dry-run，再允許 apply。

### Phase 3：資料庫與靜態投影

- 新增 revisioned `research_notes`。
- 輸出 `data/research.json`。
- 接入現有 cache-bust 與 GitHub Pages 發布。

### Phase 4：人工匯入流程

- 讓 `＋ 多筆匯入` 接受目前已整理完成的資料。
- 匯入前預覽、驗證與人工確認。
- 原始分析發布後唯讀，個人補充獨立保存。

### Phase 5：Gemini API 自動化

- 以 GitHub Actions 呼叫 Gemini API。
- 產生同一份 `research-note.v1`。
- 驗證失敗進人工審核，不直接污染正式資料。

### Phase 6：族群與個股交叉連結

- 在研究中顯示對應族群的當期市場資料。
- 在族群詳情顯示相關研究數量與最新結論。
- 保持熱度公式不變。

### Phase 7：研究指標實驗

- 累積足夠資料後再離線回測。
- 通過書面驗收門檻後，才評估 `CompositeV2`。

---

## 十、預計修改與新增的檔案

### UI 階段修改

|檔案|用途|
|---|---|
|`src/Invest.Web/Infrastructure/StaticSite/Assets/index.html`|加入筆記子頁籤、股癌列表與閱讀容器|
|`src/Invest.Web/Infrastructure/StaticSite/Assets/site.css`|子頁籤、卡片、內容頁及手機樣式|
|`src/Invest.Web/Infrastructure/StaticSite/Assets/site.js`|`notesTab` 狀態、URL、篩選、清單與詳細內容呈現|

### 後續資料階段新增／修改

|檔案|用途|
|---|---|
|`db/032_research_notes.sql`|研究文件、revision、索引與 RLS|
|`Features/Research/Models/ResearchDocument.cs`|研究輸入與輸出模型|
|`Features/Research/Services/ResearchImporter.cs`|驗證、對應、去重與匯入|
|`Features/Research/Services/ResearchProjectionBuilder.cs`|建立網站公開投影|
|`Infrastructure/Research/ResearchStore.cs`|Supabase／PostgreSQL 存取|
|`StaticSiteExporter.cs`|輸出 `data/research.json`|
|`tests/Invest.Web.Tests/ResearchTests.cs`|契約、revision、冪等及投影測試|
|`.github/workflows/...`|後續加入 Gemini 分析、驗證與發布流程|

檔名與 migration 編號應在正式開發前重新核對當時 main 分支，避免與新提交衝突。

---

## 十一、尚未確認的決策

下一次討論需要依優先順序確認：

1. `股癌` 子頁籤是否就是正式名稱，或要顯示節目全名／Logo。
2. 第一版是否需要 `＋ 匯入結論` UI，或只接受 GitHub／CLI 匯入。
3. 人工匯入接受結構化 JSON、Markdown，還是貼上一般文字後再轉換。
4. 原始分析內容是否可公開出現在 GitHub Pages。
5. 是否保存短證據摘錄與時間碼；是否完全不保存逐字稿。
6. 「我的補充」需要自由文字，還是同樣結構化成催化、風險與待驗證。
7. 股癌列表第一版真正需要哪些篩選，避免把尚未使用的欄位先塞滿 UI。
8. Gemini API 的音檔來源、金鑰保存、費用上限、重試及人工審核方式。
9. 何時才算完成一筆「核准研究」，以及誰可以修改或撤回。

---

## 十二、風險與殘酷真相

1. **最難的不是把文字塞進資料庫，而是保留它的來源與可信程度。** 若沒有來源、版本、證據及人工核准，資料愈多只會讓錯誤看起來愈權威。
2. **Podcast 提及量不等於市場熱度。** 它最多先代表研究注意力，不能直接與成交資金及市場廣度混為一談。
3. **UI 放在筆記底下，不代表可以偷用現有 notes 表。** 導覽歸類與資料責任是兩回事。
4. **`/admin888/` 的隱藏網址不是安全登入。** 只要輸出成靜態 JSON，就應先視為可能公開讀取。
5. **同時把 GitHub Actions、NotebookLM、Gemini、Claude 與 Codex 全塞入正式流程，不會更智慧，只會增加故障點。** 核心管線保持 deterministic，模型代理只處理必要環節。
6. **現在就為十個 Podcast 設計三層導覽是過度設計。** 第一版先讓「我的筆記｜股癌」真的可用，再由真實資料量決定何時擴充。

---

## 十三、本次產出與狀態

### 已完成

- 檢視既有 Investment 專案、部署結構、筆記頁與族群熱度邏輯。
- 完成 Podcast 研究資料整合架構草案。
- 完成 NotebookLM／Gemini 串接能力研究。
- 重新確認 UI 應位於「筆記」底下。
- 建立三種 UI 資訊架構比較稿。
- 將第一版推薦收斂為 `我的筆記｜股癌`。
- 完成方案 E 的 Podcast／股癌 UI，並接入正式筆記子頁籤；已移除股癌硬編碼示意資料，來源透過 Supabase 新增／編輯／移除，研究分析依實際來源產生宏觀總覽、三欄研究卡與垂直集數演進。本輪修正先前誤接水平時間軸的版本，程式與文件待完成 commit、push 與正式 Pages 發布。

### 尚未進行

- 2026-12-20 已上線 `podcast-youtube-analyze` Edge Function 與「筆記 > 股癌」匯入表單的 YouTube 連結 AI 自動填寫功能（最高權限專用，金鑰置於 Supabase Secret `GEMINI_API_KEY`，確認後寫入既有 `podcast_sources`）。
- 尚未建立獨立的修訂式 `research_notes` 資料表與定時頻道自動抓取流程。
- 尚未改變任何族群／題材／熱度公式。
- Podcast 目前沿用筆記頁的最高權限入口；來源表仍採既有 anon 可讀寫模型，正式權限收斂仍待 TODO 的 RLS 驗收；AI 分析入口則已透過 Edge Function 嚴格限定最高權限帳號。

### 相關文件

- `outputs/podcast-research-integration-plan.md`：完整資料整合與指標方案；其中「新增頂層研究頁」已由本報告的 UI 決策取代。
- `outputs/note-subtabs-ui-prototype.html`：UI 方案比較稿；正式股癌頁面已選定方案 E。
- `work/notebooklm-integration-research.md`：NotebookLM／Gemini API 串接能力研究。
- `work/podcast-architecture-research.md`：現有 Repository、資料流與指標公式盤點。

---

## 十四、下一次討論建議起點

下一次不需要重新討論整套架構，直接從以下問題開始即可：

> 確認「股癌」列表卡片與單集閱讀頁要顯示哪些真實欄位，並決定第一版由人工貼上結論，還是直接先做 Gemini API 自動輸出。

建議先用一集真實但可公開的股癌分析結果套入 UI，再凍結資料欄位。這會比繼續使用示意文字更快發現哪些欄位真正有用。
