# Investment 專案工作規則

## 回覆與溝通

- 主要使用正體中文。
- 回覆先給結論，再提供必要的證據、風險與下一步。
- 不把尚未驗證的推測說成既定事實。
- 指令需說明執行位置、用途、預期結果與錯誤時應提供的資訊。

## 每次編輯前必須重新思考

每次準備修改程式碼、文件、設定或資料前，都必須重新完成以下檢查；不得只沿用上一次編輯的假設：

1. 重新讀取目前最新且與修改範圍相關的 `Doc/`、`README.md`、`Doc/TODO.md` 及程式碼。
2. 確認目前 branch、HEAD、遠端 `main` 狀態、工作區變更與檔案實際內容。
3. 從需求、資料流、既有行為、相容性與失敗模式重新推導修改方案。
4. 比較至少一個較簡單或較安全的替代方案，說明為何選目前方案。
5. 修改後執行與風險相稱的 build、test 或執行驗證，並檢查是否產生非預期檔案。
6. 若最新文件與目前程式或舊對話矛盾，以最新 `main/Doc` 與可驗證的程式行為為準，先指出矛盾再修改。

## 文件權威順序

- `Doc/*.md` 是目前需求、環境、進度與決策的主要依據。
- `Doc/Google Sheet網頁化/*.pdf` 是歷史需求與早期架構規劃，不可直接覆蓋目前實作規格。
- `README.md` 與 `Doc/TODO.md` 用於補充目前功能、限制與未完成事項。
- Mac 最近更新的文件必須在開始新的修改前重新閱讀與比對。
- **新增 `Doc/TODO.md` 待辦時，先建「快速跳轉」表列，再寫下方詳細小節。**
  表頭、分隔列與資料列必須連續。每個 `#todo-N` 必須對應唯一的 `<a id="todo-N"></a>` 與同編號的小節。增刪或結案時同步更新標題件數、表列及小節，保留其他項目編號。

## 專案架構與資料原則

- 使用單一 Solution、單一 Web Project，以 `Features/` 按業務功能分區。
- `Domain/` 放跨功能核心模型；`Infrastructure/` 放外部系統整合；計算邏輯不可直接寫在 Razor 頁面。
- 盤後行情的權威順序是：交易所 → `data` branch 的 `imports/` → Supabase 查詢副本。
- 行情資料只增不減；發佈前必須避免使用過期或錯誤 branch 的資料。
- C# 計算服務是公式唯一來源；前端只做篩選、排序、編號與格式化。
- 使用者於 2026-11-04 核准資產績效的靜態站整合例外：由 `AssetPerformanceFormulas.cs` 的同一份 C# expression 產生瀏覽器計算模組與換匯 SQL，禁止手寫第二套金融公式；C#／瀏覽器／SQL 必須有一致性驗證。此例外不擴及其他指標。
- 歷史結果必須可追溯且穩定，不可因目前族群或股票名單改變而任意重算歷史。
- 不可自行擴大範圍至下單、投資建議、買賣訊號或尚未核准的功能。

## 執行環境

- 目標 Framework 為 `net10.0`；repo 根目錄的 `global.json` 以 .NET SDK 10.0.302 為基準，允許同一個 .NET 10 major/minor 下較新的 feature band。
- 執行前確認 `dotnet --version` 必須是 10.x；若 PATH 指向其他 SDK，先修正 shell PATH 或使用已安裝的 .NET 10 路徑，不可用 .NET 8/9 代跑。
- 專案需要的 Supabase 變數名稱為：
  - `SUPABASE_DB_URL`
  - `SUPABASE_ACCESS_TOKEN`
  - `PG_DUMP`（可選）
  - `INTRADAY_SOURCE`（可選）
- 沒有必要的環境變數或權限時，必須明確停止並報告，不可用假值繼續。

## 機密與安全

- Supabase URL、access token、資料庫密碼、GitHub token 與任何 Secret 不得寫入 repository、`AGENTS.md`、文件、log、截圖或 commit。
- 回報環境變數時只回報是否已設定，不回報值。
- `SUPABASE_ACCESS_TOKEN` 僅供資料表 DDL/Management API 使用；不可把 DDL 權限擴大給一般資料寫入帳號。
- 任何 GitHub 寫入、刪除、push 或 Actions 操作，都必須先確認精確目標與範圍。

## Git 與發佈

- `main` 保存程式碼與文件；`data` 保存行情匯入與備份；`gh-pages` 是重新產生的靜態快照。
- 不可把 `data` branch 的行情倒灌進 `main`。
- 不可手動修改 `gh-pages` 的歷史快照；應使用專案既有發佈流程。
- 進行 branch 切換、merge、rebase、reset、commit 或 push 前，先確認工作區狀態與使用者授權。
- 不使用破壞性 Git 指令覆蓋使用者未確認的工作。
- **修改一律在獨立 worktree 做（2026-12-06 使用者定案）**：只要會改檔案（程式碼、文件、設定），開工前先看自己在哪裡，
  **不必判斷有沒有其他 session 或裝置**。開 worktree 不需要另外詢問。
  - `git rev-parse --path-format=absolute --git-dir` 與 `git rev-parse --path-format=absolute --git-common-dir` 的結果不同＝已經在 worktree 裡（Claude／Codex App 開的，或使用者指定的），直接在裡面做。
    一定要帶 `--path-format=absolute`：在主資料夾的子目錄執行時，不帶的話一個回絕對路徑、一個回 `../.git`，會誤判成已在 worktree（2026-12-06 實測）。
  - 結果相同＝在 repo 主資料夾：自動開一個新的 worktree，之後的修改、測試、commit、push 全部在那裡做；**主資料夾不改檔、不 commit**，只在收尾時 fast-forward：

    ```powershell
    git fetch origin main
    git worktree add -b <claude或codex>/<工作名稱> ../Invest-worktrees/<工作名稱> origin/main
    ```

  - 新 worktree 沒有 `bin/`、`obj/`：第一次跑 .NET 測試前先 `dotnet restore Invest.sln`，否則 `--no-restore` 會失敗。
  - 新 worktree 沒有 `data/`（不進版控）。要在本機 export／預覽而需要行情快取時，在 worktree 根目錄執行
    `git fetch origin data` 與 `git worktree add --detach data origin/data`。**不要用符號連結**：`.gitignore` 的 `data/` 只忽略資料夾，
    名為 `data` 的連結會被 `git add -A` 加進 commit（2026-12-06 實測）。
  - 只讀的工作（查資料、讀文件、跑唯讀指令）不用開 worktree。
  - 不用 `git stash`：stash 清單是整個 repo 共用的（2026-11-29 主資料夾已累積 5 筆，含別的 Agent 的半成品），容易拿到或蓋到別人的工作。
  - 推送與收尾見下方〈推送 `main` 前的固定檢查〉。
- **每次 commit 前，先判斷這次改動是否需要同步更新 `Doc/完成進度.md`、
  `Doc/版本紀錄.md` 或 `Doc/TODO.md`**（新功能上線、狀態改變、待辦項目定案或解決都算）。
  這三份文件是別人換裝置接手時唯一會讀的「目前狀態」，commit 訊息本身不算數；
  不要等使用者發現文件沒更新才回頭補，也不要覺得「程式碼有講清楚就好」。
  判斷不需要更新時（例如純粹修 bug、沒有對外可見的狀態變化），可以不改，
  但要能講出為什麼不用改。
- `Doc/版本紀錄.md` 只留當季；每季結束後把那一季整段搬到 `Doc/版本紀錄-YYYYQn.md`（只搬移、不改內容）。查舊紀錄時兩邊都要搜尋。
- **`Doc/完成進度.md` 的排版是固定規格（2026-11-09 使用者定案），任何 Agent 更新都必須遵守**：
  只有 7 個 `##` 小節，順序固定為「說明 → 專案關鍵數字 → 排程 Action → 現況摘要 →
  已經能做的事 → 踩過並且已經解掉的坑 → 最新已發布版本」，不得新增、刪除、改名或調換；
  每一節的格式（表格欄位、固定列、條列寫法、新列加在哪裡、最新已發布版本只留最近 5 次）
  寫在該檔〈說明〉的「排版規格」表，更新前先讀一次。帶日期的異動與除錯過程寫進
  `Doc/版本紀錄.md`、還沒完成或等驗收的寫進 `Doc/TODO.md`，不准為了塞內容在表格外加段落或新標題。

### 已驗證的網站更新／發佈流程

以下是已實際成功跑通的流程。執行位置一律是 repo 根目錄；網站要發布的程式碼與 workflow 必須先推到 `main`，否則 Actions 會用舊的 commit 產生網站。

#### 1. 先判斷要跑哪一種流程

| 情境 | Actions 參數 | 行為 |
|---|---|---|
| 只有程式碼／畫面／文件要更新，或收盤行情尚未公布 | `publish-only=true`（**手動觸發的預設值**） | 使用 `data` branch 既有快取，跑測試（.NET、Node、日 K 快取版本）、export、發布；不回補今日行情、不寫入 `data`、不同步 Supabase、不做備份／心跳。**任何一項測試失敗都不會發布**（見下方〈失敗時的固定判斷順序〉） |
| 要更新今天的行情、資料庫與網站 | `publish-only=false`（**要顯式指定**） | 完整執行「回補 → 保存 `data` → 同步／對帳 Supabase → 備份 → export → 發布」；備份每個收盤週期（台北 18:00 起算）只做一次，本週期已有通過驗證的備份就略過，要強制重做用 `backup-only=true`；15:00 前啟動會被守衛擋下 |

手動觸發（`workflow_dispatch`）的預設值是 `publish-only=true`，因為手動觸發幾乎都是「把目前 `main` 發出去」。
每天那三場排程是 `schedule` 事件，**不套用 `workflow_dispatch` 的 default**，所以照樣跑完整流程。

不要在收盤前為了發布畫面而跑完整流程。完整流程會等今天的 `data/imports/YYYY-MM-DD.json`，最晚重試到台北時間 21:00。
`daily-snapshot.yml` 已有「擋下盤中啟動的完整流程」守衛：手動觸發、`publish-only=false`、今天不是確定休市、而且現在還不到 15:00 時，
直接紅燈中止而不進回補迴圈。看到那個紅燈不要重跑，改用 `publish-only=true`，或等收盤行情公布後再跑完整流程。

`daily-snapshot.yml` 已將兩種流程分開併發鎖：完整快照使用 `daily-snapshot`，
`publish-only=true` 使用 `daily-snapshot-publish`。因此完整流程正在回補或備份時，
仍可安全啟動只讀 `data` 快取的畫面發布；不要為了讓發布插隊而取消正在執行的完整快照。

#### 2. 推送 `main` 前的固定檢查

PowerShell 在**自己的 worktree** 根目錄執行（見〈Git 與發佈〉的「修改一律在獨立 worktree 做」）：

```powershell
git status --short --branch
git log -1 --oneline
git diff --check

# 這個專案只能用 .NET 10；若 PATH 仍指到 .NET 8/9，改用已安裝的 .NET 10 完整路徑。
$dotnet10 = 'C:\Users\frank_chiang\AppData\Local\Microsoft\dotnet\dotnet.exe'
& $dotnet10 --version
& $dotnet10 test 'tests\Invest.Web.Tests\Invest.Web.Tests.csproj' -c Release --no-restore --logger 'console;verbosity=minimal'

# Node 測試也是 CI 的發布門檻（daily-snapshot.yml 的「驗證前端與工作流程契約」，Node 24、Linux）：
# 推送前先在本機跑；只在 macOS 通過的測試（例如依賴 /dev/stdout、/usr/bin 沒有的 dotnet）到 CI 會被擋下。
node --test tests/*.test.mjs
python -m unittest discover -s tests -p 'test_*.py'
```

確認測試通過、沒有未預期的檔案後，才在使用者已授權的前提下，於自己的 worktree 執行：

```powershell
git add -A                     # 自己的 worktree 裡只有這次的修改，所以可以用 -A
git diff --cached --check
git diff --cached --stat
git diff --cached --name-only
git commit -m "描述這次修改"
git fetch origin main
git log --oneline HEAD..origin/main   # 有輸出＝別人已經推了新 commit：先 git rebase origin/main，再重跑上面全部測試
git push origin HEAD:main
```

push 成功後收尾（`<主資料夾>` 是 repo 主資料夾的路徑；`git worktree remove` 要在主資料夾執行，不能在要刪的 worktree 裡）：

```powershell
git -C <主資料夾> status --short           # 必須是空的；不是空的就不動主資料夾，回報給使用者
git -C <主資料夾> merge --ff-only origin/main
git -C <主資料夾> worktree remove ../Invest-worktrees/<工作名稱>   # 有 data 子 worktree 時先移除它
git -C <主資料夾> branch -d <claude或codex>/<工作名稱>
```

推送前若發現 `.git` 權限錯誤，先修正目前使用者對 repo `.git` 的寫入權限，再重試原指令；不要刪除不確定來源的 `index.lock`，也不要用 `reset --hard` 覆蓋工作內容。

**改動 `src/Invest.Web/Features/Assets/Ocr/**` 或 `src/Invest.Web/Infrastructure/Ai/Cli/**` 時，push 完還沒結束。** OCR Worker 是常駐在各台機器上的自包含 EXE／LaunchAgent，**不會**跟著網站發布更新；不重新 build 就會出現「repo 已修好、正式環境還在跑舊版」。2026-09-11（筆記 #61）讓舊的 2 秒輪詢版跑了兩天半，燒掉整期 88% 的 Supabase Edge Function 額度；2026-10-13 公司 Windows 沒重建，三欄股數修正對使用者無效。所以：

0. **先升版**：把 C# `OcrWorkerVersion.Current` 與 `site.js` 的 `ASSET_AI_OCR_WORKER_VERSION` 一起 +1。`OcrWorkerVersionTests` 用程式指紋擋下「改了 OCR 程式沒升版」，失敗訊息會給新的指紋。網站發布後，交給尚未重建之 Worker 的上傳會在畫面上顯示黃色警告——這是提醒，不是可以略過的理由。
1. **重建一律在主資料夾執行**：push 後先照上面的收尾，讓主資料夾 fast-forward 到剛推的 commit（主資料夾有未提交的檔案就停下回報，不要重建）。
   原因：Windows 排程指向主資料夾的 `scripts\run-ocr-worker-windows.ps1` 與 `publish\ocr-worker-win-x64`；在 worktree 裡跑 `publish-ocr-worker-windows.ps1`
   會把新 EXE 放進 worktree，排程照跑舊版，worktree 刪掉後新 EXE 也跟著消失。
2. 公司 Windows：先 `Disable-ScheduledTask`＋`Stop-ScheduledTask`（EXE 執行中會被鎖住無法覆寫；排程每 2 分鐘會補啟動），再 `scripts\publish-ocr-worker-windows.ps1`，最後 `Enable-ScheduledTask`＋`Start-ScheduledTask`。
3. 家裡 Mac：以 `scripts/install-ocr-worker-launchagent-macos.sh` 重新發布並重載 LaunchAgent。它發布到固定的 `~/Library/Application Support/Invest/ocr-worker`，`PUBLISHED_COMMIT` 會記下主資料夾當時的 commit。
4. **用啟動訊息核對版本**，不要只看「排程 Running」——啟動訊息要含「AI OCR v{目前版本}」與「在線詢問：指名回應」（Mac 另有「Worker 發布版本：{commit}」）；沒有「AI OCR v」字樣的就是 2026-10-13 之前的舊版。

#### 3. 觸發網站發布

程式碼已在 `main` 後，使用 GitHub CLI 觸發既有 workflow；不手動改 `gh-pages`：

```powershell
# 只發布目前 main 的程式碼／畫面，使用 data branch 現有快取（最常用）
# publish-only 已是手動觸發的預設值，但仍顯式帶著：指令本身要看得出跑的是哪一種流程。
gh workflow run daily-snapshot.yml --ref main -f trading-days=300 -f publish-only=true

# 收盤後確定要完整更新今日資料時才使用；publish-only 必須顯式指定 false，
# 省略會套用預設值 true 而變成純發布。15:00 前執行會被守衛擋成紅燈。
gh workflow run daily-snapshot.yml --ref main -f trading-days=300 -f publish-only=false
```

指令會回傳 workflow run URL；取出其中的 run ID 後監看：

```powershell
gh run watch <RUN_ID> --exit-status --interval 10
gh run view <RUN_ID> --json status,conclusion,headSha,url,jobs
```

成功條件是 `conclusion` 為 `success`，且 `headSha` 是剛推到 `main` 的 commit。`publish-only=true` 的成功 run 應看到測試、輸出靜態網站、發布 Pages 成功；回補行情、同步／對帳、備份、心跳與警報步驟應為 skipped，這是預期行為，不是漏跑。

#### 4. 發布後固定驗證

正式網址是 `frank-invest.github.io`（單一網址，訪客模式為預設，監控者／最高權限
要登入才能拿到，見筆記 #37）；舊網址 `qwe953751.github.io/Investment/` 只發空白頁，
驗證時**不要**拿這個根目錄的 `manifest.json` / `site.js` 來檢查，一定會 404 或抓到
空白頁，不是發布失敗。

先驗證遠端分支，再驗證公開檔案；不要只看到 Actions 綠燈就宣稱網站已更新：

```powershell
git ls-remote origin main gh-pages
gh api 'repos/frank-invest/frank-invest.github.io/git/refs/heads/gh-pages'

$manifest = gh api 'repos/frank-invest/frank-invest.github.io/contents/manifest.json?ref=gh-pages' | ConvertFrom-Json
$json = [Text.Encoding]::UTF8.GetString([Convert]::FromBase64String(($manifest.content -replace '\s','')))
$data = $json | ConvertFrom-Json
$data.version
$data.latestTradingDate
$data.generatedAt

$response = Invoke-WebRequest -UseBasicParsing 'https://frank-invest.github.io/manifest.json?verify=YYYYMMDD'
$online = $response.Content | ConvertFrom-Json
$response.StatusCode
$online.version
$online.latestTradingDate
```

再檢查線上 `site.js` 確實包含這次功能的字串（例如指數今年漲跌點數與盤中族群熱絡資料）：

```powershell
$response = Invoke-WebRequest -UseBasicParsing 'https://frank-invest.github.io/site.js?verify=YYYYMMDD'
$response.StatusCode
$response.Content -like '*yearToDatePointSuffix*'
$response.Content -like '*intraday_topic_heat_latest*'
```

排行檔（`data/{期間}-{日期}.json.gz` 與 `data/single-{期間}-{日期}.json.gz`，共 1,200 個）自 2026-10-24 起事先 gzip：
GitHub Pages 以 `application/gzip` 原樣送出、**不帶 `Content-Encoding`**，瀏覽器不會自動解壓，由 `site.js` 的 `decodeStaticJson()` 解壓
（舊瀏覽器改用自帶的 `fflate.min.js`）。看內容要先解壓，不要直接在瀏覽器打開（只會下載到壓縮檔）；舊檔名 `.json` 應為 404：

```powershell
$v = [DateTimeOffset]::UtcNow.ToUnixTimeSeconds(); $base = 'https://frank-invest.github.io'
$d = (Invoke-RestMethod "$base/manifest.json?verify=$v").dates[-5]
$tmp = Join-Path $env:TEMP "60-$d.json.gz"
$r = Invoke-WebRequest -UseBasicParsing "$base/data/60-$d.json.gz?verify=$v" -OutFile $tmp -PassThru
$r.StatusCode; $r.Headers['Content-Type']      # 200；application/gzip，而且沒有 Content-Encoding
$gz = [IO.Compression.GZipStream]::new([IO.File]::OpenRead($tmp), [IO.Compression.CompressionMode]::Decompress)
$reader = [IO.StreamReader]::new($gz, [Text.Encoding]::UTF8)
$doc = $reader.ReadToEnd() | ConvertFrom-Json; $reader.Dispose()
$doc.key; $doc.rows.Count
(Invoke-WebRequest -UseBasicParsing "$base/fflate.min.js?verify=$v").StatusCode   # 舊瀏覽器的解壓備援，應為 200
```

macOS／Linux 對應寫法：`curl -sS "$BASE/data/60-$D.json.gz?verify=$V" | gunzip | head -c 300`。

網站合計大小也要看（Pages 上限 1 GB；`publish-gh-pages.sh` 推送前的容量守門在 700 MB 警告、900 MB 中止，2026-10-24 改版前是 948.0 MB、2026-10-25 改版後實測 264.8 MB）：

```powershell
gh api 'repos/frank-invest/frank-invest.github.io/git/trees/gh-pages?recursive=1' --jq '{truncated, total: ([.tree[] | select(.type=="blob") | .size] | add)}'
```

`truncated` 必須是 `false`，否則加總不完整。

`gh-pages` API 已有新版本但公開 URL 暫時仍是舊版時，先視為 CDN 快取延遲，等待後重試；以 `gh-pages` 的 `manifest.json` 版本與公開 URL 最終同版為完成條件。不要用舊的本機 `publish/site` 直接覆蓋網站；export 路徑錯誤或本機快取過期時，指令仍可能成功但發布錯快照。

`frank-invest/frank-invest.github.io` 這個 repo 屬於另一個 GitHub 組織，`gh api` 讀取需要
frank-invest org 擁有者帳號的權限（本機 `gh auth status` 顯示已登入的帳號要有這個
repo 的讀取權，否則 `gh api repos/frank-invest/...` 會 404 而不是權限錯誤，容易誤判成
「repo 不存在」）。CI 推送用的是只登記在這個 repo 的 deploy key `FRANK_INVEST_DEPLOY_KEY`
（2026-11-08 起；過渡期失敗才退回個人 token `FRANK_INVEST_PAT`，見 `Doc/TODO.md` #36）。

#### 5. 失敗時的固定判斷順序

1. 先用 `gh run view <RUN_ID> --json jobs` 找第一個失敗步驟，不要直接重跑整輪。
   若第一個失敗的是 `驗證計算公式`、`驗證前端與工作流程契約` 或 `驗證日 K 快取版本`，這是**發布門檻在擋**：export 仍會跑完，
   但兩個發布步驟與兩個盤中 CDN 重算步驟會是 skipped，網站維持上一個版本，「每日排行快照」警報會亮。
   看失敗的測試名稱：真的壞了就修；只在 CI 的 Linux 才現形的環境差異就修測試，不要放寬或拿掉門檻；確認修好後用 `publish-only=true` 重發。
2. 若是發布步驟失敗，檢查 `publish/site` 是否由本次 export 產生、以及 `scripts/publish-gh-pages.sh` 的輸出；不要手改 `gh-pages`。
   若 log 有「容量守門」的 `::error::`：超過 900 MB 就看各類別大小是誰撐大的（不要直接調高 `GH_PAGES_SIZE_LIMIT_BYTES`，Pages 本身上限是 1 GB）；
   「未壓縮的排行檔」代表 export 輸出目錄沒清乾淨、`.json` 與 `.json.gz` 混在一起，改用全新的空目錄重新 export，不要手動刪檔後硬推。
3. 若是完整流程的回補失敗，先判斷是否尚未到收盤資料公布時間、官方 API 被擋或確實是休市日；只改畫面時改用 `publish-only=true`。
   若失敗的是「擋下盤中啟動的完整流程」，代表在 15:00 前用 `publish-only=false` 啟動了完整流程，這是守衛按預期擋下，不是故障——不要重跑同一組參數。
4. 若是 `心跳與狀態` 因 `db/013_intraday_topic_heat.sql` 未套用而失敗，確認 workflow 已包含 `publish-only != true` 的跳過條件，再用目前 `main` 重新觸發 publish-only；publish-only 不會偷偷套 migration。
5. `db/013_intraday_topic_heat.sql` 必須在明確授權後，以獨立的資料庫 migration 流程套用；不可為了讓網站發布成功把 DDL 混進一般發布流程，也不可用假資料補結果。
6. 匯出網站不連公開資訊觀測站：K 線營收公告日只讀 `data/imports-revenue-filings/`。每日完整流程的 `更新營收公告日期` 另外增量更新它，失敗只亮「營收公告日期」黃色警報，不擋發布，下一輪會從上次查到的日期接著補，日期仍是官方公告日。警報連亮多天才需要處理：先看該步驟的 log，或手動跑 `gh workflow run backfill-market-data.yml --ref main -f task=revenue-filings`。
7. 若推送 `data` 時出現「其他流程改了同一個檔案，無法自動合併」，代表兩條流程寫了同一個檔，`scripts/push-data-branch.sh` 已停下、沒有覆蓋任何資料。先比對兩邊內容，不要強制推送。

## 驗證與除錯

- 優先先重現問題，再用最小範圍修改。
- 對資料正確性、權限、分支來源、工作目錄、快取與時間排程保持懷疑。
- 遇到環境錯誤時，區分 SDK/PATH、NuGet/網路、應用程式設定、外部 API、資料庫權限與程式本身。
- 任何聲稱「已修好」的結論都必須附上實際驗證結果。
