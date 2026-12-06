---
name: ai-cli-headless-worker
description: 從服務程式（背景 Worker、排程、API）以子程序呼叫 Claude Code CLI 或 Codex CLI，用訂閱登入而非 API key，取得符合 JSON Schema 的結構化輸出，並在多個 Agent 之間備援。涵蓋參數、UTF-8、stdin、逾時、結果分類、「沒成功就換」路由、已知的坑（錯誤在 stdout JSON、$schema 2020-12 被拒、背景服務讀不到登入、Windows 字碼頁）與測試方法。用在把 AI CLI 當後端、或 AI 備援「明明有設定卻沒用上」時。
---

# 用 AI CLI 當後端 Worker

CLI 的參數與輸出格式會隨版本改變。下面的參數 **最後驗證：2026-10-18**（Claude Code CLI 2.1.295～2.1.302、當時的 Codex CLI），新專案使用前重跑一次「真實端到端」驗證。

## 1. 啟動子程序

- 參數用**陣列**傳（.NET `ProcessStartInfo.ArgumentList`、Node `spawn(cmd, args)`），不要拼成一個 shell 字串。
- **stdout／stderr 固定用 UTF-8 解讀**。.NET 在 Windows 預設用主控台字碼頁（繁中是 950／Big5），中文被讀壞，連帶吃掉 JSON 的引號與反斜線；Mac／Linux 測不出來。
- **stdin 給空的**（`< /dev/null`、或不要重導向成一條不關閉的管線）。有的 CLI 在 stdin 是未關閉管線時會一直等 EOF，看起來像當掉、最後逾時。
- 逾時要殺**整個程序樹**（`Process.Kill(entireProcessTree: true)`），並把逾時當成「暫時性失敗」。
- 要用訂閱登入時，啟動前**移除 API key 類環境變數**（`OPENAI_API_KEY`、`CODEX_API_KEY`、`ANTHROPIC_API_KEY`、`ANTHROPIC_AUTH_TOKEN`），否則 CLI 會改用 key 計費。
- 工作目錄給一個只含輸入檔的暫存資料夾。

## 2. 參數（最後驗證 2026-10-18）

**Codex**（結果用 `-o` 寫成 UTF-8 檔案，不經 stdout，所以不受字碼頁影響）：

```text
codex exec --ephemeral --sandbox read-only --ignore-user-config --ignore-rules --skip-git-repo-check --json
  --image <圖片路徑> --output-schema <schema.json> [--model <模型>]
  [-c model_reasoning_effort="<effort>"] [-c service_tier="<tier>"]
  -o <輸出檔> "<指示>"
```

**Claude Code**（結構化結果在 stdout JSON 的 `structured_output`）：

```text
claude --restricted --allowedTools Read --permission-mode dontAsk --permission-prompts none
  --no-session-persistence --output-format json --json-schema '<schema 內容>'
  [--model <模型>] [--effort <effort>] -p "請先使用 Read 工具讀取這個路徑的圖片檔案：<絕對路徑>\n\n讀取後，<指示>"
```

- Claude 沒有 `--image`：讓它用 Read 工具讀，prompt 裡寫**絕對路徑**並要求先讀取。
- **Claude 的 `--json-schema` 會拒絕頂層 `$schema` 指向 2020-12 的 Schema**（在呼叫模型之前就 exit 1，stderr 是 `not a valid JSON Schema`），與登入無關。送給 Claude 前把 `$schema` 移除；Codex 照原樣。
- `--restricted`＋`dontAsk`＋`--permission-prompts none`：無人值守時一律拒絕未授權動作，不會卡著等核准。

## 3. 結果分類（順序很重要）

1. **exit 0 且有內容 → 成功**，最先判斷，之後不再用關鍵字覆寫。否則結果裡的數字（例如 429、401）會被誤判成額度或認證錯誤。
2. 只有失敗時才判斷原因，而且只掃 **stderr ＋ stdout 中非 JSON 的行**（不掃結果內容）：
   - 額度：`quota`、`rate limit`、`usage limit`、`too many requests`、獨立的 `429`
   - 認證：`not logged in`、`unauthorized`、`authentication`、獨立的 `401`
   - 暫時性：`timeout`、`connection`、`overloaded`、獨立的 `502/503/504`
   - 裸數字狀態碼要求前後不是數字（`(?<!\d)429(?!\d)`），不用 `\b`（在全形字元邊界行為不穩）。
3. 寫進 log 的診斷文字先遮掉 `token=…`、`api_key: …`、`bearer …`，並截到 1,000 字。

## 4. 路由：「沒成功就換」

- 換不換下一個 Agent **只看結果**：沒拿到可用結果就換。不要只在「額度用完／未登入／找不到 CLI」時才換。
  實例：額度用完的訊息只出現在 `--json` 的 JSON 事件裡，分類器看不到，被判成一般失敗；舊規則因此一次都沒試第二個 Agent，整批掉到最差的備援。
- 額度用完可以記一段冷卻時間，期間跳過該 Agent；其他失敗不記。
- 所有 Agent 都失敗時丟例外，交給上一層的備援（另一台機器、非 AI 的方法），並把每個 Agent 的失敗原因第一行帶上去，畫面上看得到。
- 用驗證器檢查結構化結果（欄位、數值範圍、加總一致）；驗證不過也算「沒成功」。

## 5. 已知的坑

| 症狀 | 原因 | 最後驗證 |
|---|---|---|
| 失敗了卻在 stderr 找不到原因 | 兩個 CLI 的錯誤都在 **stdout 的 JSON**：Codex `--json` 是 `{"type":"error"}`／`turn.failed` 事件；Claude 是 `{"is_error":true,"result":"Not logged in · Please run /login"}` | 2026-10-16 |
| 額度用完的訊息 | `You've hit your usage limit … try again at <時間>` | 2026-10-16 |
| Claude 備援從來沒成功過 | Schema 的 `$schema` 2020-12 被拒（見上），只有用正式 Schema 跑才看得到 | 2026-10-17 |
| 桌面 App 開著且已登入，Worker 仍顯示未登入 | App 內建的 CLI 單獨執行是未登入狀態，且路徑含版本號；要另外安裝並登入 CLI（`claude auth login`）。判斷登入用 `claude auth status --text` 的結束碼 | 2026-10-18 |
| 終端機正常、背景服務顯示未登入 | 背景環境少了 `USER` 等變數，CLI 讀不到鑰匙圈。模擬時用 `env -i HOME="$HOME" USER="$USER" PATH=<最小 PATH>` | 2026-10-17 |
| Windows 上 JSON 解析失敗（`'\' is an invalid start…`） | 子程序 UTF-8 輸出被用字碼頁 950 讀 | 2026-10-17 |
| 從 AI 工具的 shell 跑測試卡到逾時（exit 137） | Codex 在等 stdin EOF | 2026-10-16 |
| 測試全綠，正式環境照樣失敗 | 測試自己捏造 stderr，形狀和 CLI 真實輸出不同 | 2026-10-16 |

## 6. 測試與除錯

- **錄下真實輸出當測試資料**：用 Worker 的完整參數真的跑一次（成功、未登入、額度用完、Schema 被拒），存下 stdout／stderr／exit code，餵給真正的分類器與路由器。
- **反向檢查**：把路由改回舊規則，新測試要轉紅。
- **轉接腳本**：把 Worker 設定的 CLI 路徑指向這支腳本，看見 CLI 實際收到與吐出的東西（用完刪掉 log，裡面有 prompt）：

```sh
#!/bin/sh
# 用法：REAL_CLI=/path/to/claude；把 Worker 的 CLI 路徑設成這支腳本。
log="${TMPDIR:-/tmp}/cli-trace.$$"
{ echo "pwd: $(pwd)"; for a in "$@"; do printf 'arg: %s\n' "$a"; done; } > "$log"
"$REAL_CLI" "$@" > "$log.stdout" 2> "$log.stderr"
code=$?
echo "exit: $code" >> "$log"
cat "$log.stdout"
cat "$log.stderr" >&2
exit "$code"
```

- **端到端**：用正式的指示與 Schema、真的 CLI、合成的輸入（例如用 PIL 畫的假截圖），跑到驗證器。只確認「失敗了、有換 Agent」不夠，要跑到下一個失敗點並確認訊息是預期的。
- 想知道 Schema 會不會被接受：未登入時 Claude 也會先驗證 Schema；被拒是 stderr 的 `not a valid JSON Schema`，通過才會走到 stdout 的 `Not logged in`。
- 使用者提供的真實截圖含個資，只放暫存區，不進 repo、文件、測試；測試用合成資料。

## 7. 部署

Worker 是常駐程式，不會跟著網站發布更新。改了 Worker 端程式要升版並重建每一台機器，並用啟動訊息核對版本（見 deployed-component-version-gate）。
