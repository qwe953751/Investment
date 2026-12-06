---
name: remote-ops-commands
description: 寫給使用者貼到另一台機器（公司 Windows PowerShell、別台 Mac、伺服器）執行的指令：自帶前置條件、失敗就在改動狀態前停下、用 try/finally 還原狀態、寫清楚預期輸出與出錯要貼回什麼；附 zsh、bash 3.2、PowerShell、Windows 編碼、背景服務環境等跨平台地雷。凡是要使用者自己執行指令、或寫維運腳本時使用。
---

# 給使用者貼到別台機器的指令

我看不到對方的機器。指令一定會在**錯的目錄、錯的 shell、半途失敗**的情況下被執行，要預先擋住。

實際事故：給了一串「git pull → 停排程 → 發布 → 啟動排程」，沒先切到 repo 目錄。使用者在 `C:\WINDOWS\system32` 貼上，
`git pull` 與發布都失敗，但 PowerShell 不會因錯誤停下，停／啟排程照樣執行，白白重啟了舊版程式。

## 規則

1. **自帶前置條件**：第一段先切到正確目錄並驗證（repo 存在、branch 正確、工具版本正確），不符就 `throw`／`exit 1`，停在動到任何狀態之前。
   路徑從已知資訊推導（例如從排程設定裡的 `-File "…"` 推出 repo 根目錄），不要假設使用者知道。
2. **原生指令要自己檢查結束碼**：PowerShell 的 `$ErrorActionPreference = 'Stop'` 管不到 `git`、`dotnet` 這類外部程式，每個之後都要檢查 `$LASTEXITCODE`。
3. **改變狀態的步驟用 try/finally**（停用排程、停服務、改設定）：不論成敗都把狀態還原。
4. 註明用哪種 shell、要不要系統管理員權限（預設用一般權限）。
5. 寫清楚**預期輸出**，以及**出錯時請使用者貼回哪一段**。
6. **指令放在當輪最後一則訊息**，自成一體。不要寫「指令在上一則」：中途的訊息會被收合，使用者隔幾小時回來找不到。使用者再問就完整重貼。
7. 佔位字整段獨立：寫 `<貼上整串 token>`，不要寫 `sbp_你的token`（會被貼成 `sbp_sbp_…`）。憑證請使用者自己寫進設定檔，不要貼進對話。
8. 多步驟、會重複做的維運，做成 repo 內的腳本，比每次貼一長串可靠。

## PowerShell 範本

```powershell
# 用一般（非系統管理員）的 PowerShell 視窗執行，整段一次貼上。
$ErrorActionPreference = 'Stop'

# ── 前置條件：任何一項不符就停下，什麼都還沒改 ──
$repo = '<repo 的完整路徑>'
if (-not (Test-Path (Join-Path $repo '.git'))) { throw "找不到 repo：$repo" }
Set-Location $repo
git pull --ff-only origin main
if ($LASTEXITCODE -ne 0) { throw "git pull 失敗（exit $LASTEXITCODE），什麼都還沒改" }

# ── 會改變狀態的部分：finally 保證排程一定被恢復 ──
$task = '<排程名稱>'
Disable-ScheduledTask -TaskName $task | Out-Null
Stop-ScheduledTask -TaskName $task
try {
    & .\scripts\<腳本>.ps1
    if ($LASTEXITCODE -ne 0) { throw "<腳本> 失敗（exit $LASTEXITCODE）" }
}
finally {
    Enable-ScheduledTask -TaskName $task | Out-Null
    Start-ScheduledTask -TaskName $task
}

# ── 核對 ──
Get-ScheduledTask -TaskName $task | Select-Object TaskName, State
```

> 預期：最後顯示 `State` 為 `Running` 或 `Ready`，<程式的啟動訊息含版本 X>。
> 出錯時：請貼回紅字的整段，以及 `git log -1 --oneline` 的輸出。

## bash／zsh 範本

```bash
set -euo pipefail
repo="<repo 的完整路徑>"
cd "$repo" || { echo "找不到 repo：$repo" >&2; exit 1; }
[ "$(git rev-parse --abbrev-ref HEAD)" = "main" ] || { echo "不在 main，停止" >&2; exit 1; }
git pull --ff-only origin main
# ... 之後的步驟
```

## 跨平台地雷（皆實際踩過或已實測）

| 環境 | 症狀 | 原因與解法 |
|---|---|---|
| zsh | `echo =====` 印出 `===== not found`，`&&` 後面的指令都沒跑 | zsh 把 `=字` 當成指令路徑展開。分隔線用 `echo "-----"` 或加引號 |
| zsh | `git push origin $SHA:refs/heads/main` 推錯東西 | `$VAR:r…` 會被當成修飾字。一律寫 `"${SHA}:refs/heads/main"` |
| macOS 內建 bash 3.2 | 腳本跑到最後才 `unbound variable` 失敗 | UTF-8 下 `$var` 後面緊接全形字元（例如 `$date（`）會被當成變數名的一部分。變數一律加大括號 `${var}` |
| macOS | `date -d '18:00'` 失敗 | `-d` 是 GNU date；macOS 用 `date -j -f`，或在 CI（Linux）才用 `-d` |
| PowerShell | 前面失敗了，後面照樣執行 | 外部程式失敗不會觸發 `Stop`，檢查 `$LASTEXITCODE` |
| Windows PowerShell 5.1 | `curl` 行為怪異 | `curl` 是 `Invoke-WebRequest` 的別名，要真的 curl 用 `curl.exe` |
| Windows PowerShell 5.1 | 寫出的檔案別的程式讀成亂碼 | `Out-File` 預設 UTF-16LE、`Set-Content` 預設系統字碼頁；指定 `-Encoding utf8` |
| Windows + .NET | 子程序的中文輸出變亂碼、JSON 解析失敗 | .NET `Process` 預設用主控台字碼頁（繁中 Windows 是 950／Big5）讀 stdout。設定 `StandardOutputEncoding = new UTF8Encoding(false)`；Mac／Linux 測不出來 |
| 任何 CLI | 指令卡住直到逾時，沒有任何輸出 | 有些 CLI 在 stdin 是未關閉的管線時會一直等 EOF。從腳本或 AI 工具呼叫時加 `< /dev/null` |
| 背景服務（LaunchAgent、工作排程器） | 在終端機正常，排程裡失敗或顯示未登入 | 環境不同：PATH 很短、沒有 shell 設定檔的變數。用 `env -i HOME="$HOME" USER="$USER" PATH=<最小 PATH>` 模擬；少了 `USER` 時，讀鑰匙圈的 CLI 會誤判成未登入 |
| 背景程序 | 印環境變數除錯時洩漏密碼 | 只看需要的變數：`ps eww -p <PID> -o command= \| tr ' ' '\n' \| grep -E '^(USER\|HOME)='`，不要整段印出 |
| Mac | 本機長時間背景任務跑了 11 小時才結束 | Mac 睡眠時整個凍住。查睡眠：`pmset -g log`，看 `Sleep`／`Wake` 事件；要長時間觀察改用 CI 的 log |
| 任何 shell | 一段指令貼到錯的目錄 | 規則 1：第一行就 `cd` 並驗證 |
