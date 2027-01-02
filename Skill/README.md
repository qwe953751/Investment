# 通用 Skill 合集

從 Invest 專案（2026-08～12）抽出來、可以搬到其他專案用的 16 個 skill，加上一份全域指令。2026-12-06 整理。

**正本在 GitHub 的 `qwe953751/Investment` repo 的 `Skill/` 資料夾**；要修改就改那裡，其他地方的副本以它為準。

- 每個資料夾就是一個 skill：資料夾名稱＝`SKILL.md` 裡的 `name`，**整個資料夾一起複製**（有些附了腳本或範本）。
- 格式是 Claude Code 與 Codex 共用的 `SKILL.md`（frontmatter 只有 `name`、`description`），兩邊放同一份即可。
- `cross-project-reuse/` 不是 skill：它是「實作前先查現成模板與其他專案」的規則、工具與模板，用自己的安裝腳本裝進全域指令，見[說明](cross-project-reuse/README.md)。
- `global-instructions.md` 不是 skill：裡面的規則每一句回覆都要遵守，要貼進全域指令檔。
- 寫著「最後驗證」的內容（CLI 參數、雲端額度、API 行為）會隨時間改變，在新專案使用前重新驗證一次。

## 怎麼移植

| 想要的效果 | 放哪裡 |
|---|---|
| 所有專案都能用（Claude Code） | `~/.claude/skills/<名稱>/` |
| 只有某個專案能用（Claude Code） | `<專案>/.claude/skills/<名稱>/`，可以 commit 進 repo 讓其他裝置也有 |
| 所有專案都能用（Codex） | `~/.codex/skills/<名稱>/` |
| 全域指令 | `global-instructions.md` 的〈A〉貼進 `~/.claude/CLAUDE.md` 與 `~/.codex/AGENTS.md`；〈B〉只貼進 `~/.claude/CLAUDE.md` |

先取得最新版（任何一台裝置都可以，不需要整個專案環境）：

```bash
git clone --depth 1 https://github.com/qwe953751/Investment.git /tmp/investment-skill
```

複製單一個：

```bash
cp -R /tmp/investment-skill/Skill/multi-agent-git-safety ~/.claude/skills/
```

一次全部裝到 Claude 與 Codex 的全域位置：

```bash
mkdir -p ~/.claude/skills ~/.codex/skills && for d in /tmp/investment-skill/Skill/*/; do cp -R "$d" ~/.claude/skills/; cp -R "$d" ~/.codex/skills/; done
```

裝好後開一個新的 session 才會載入。

## 清單

批次是建議的導入時機：**一**＝下一個專案開工前就裝；**二**＝用到該技術時再裝；**三**＝遇到同類需求再裝。

| # | Skill | 用途 | 適用範圍 | 批次 | 附檔 |
|---|---|---|---|---|---|
| 1 | [project-handoff-docs](project-handoff-docs/SKILL.md) | 交接文件（AGENTS.md、完成進度、版本紀錄、TODO、裝置接手、開發環境）與 commit 前的更新判斷 | 任何專案 | 一 | 範本、pre-commit hook |
| 2 | [handoff-implementation-spec](handoff-implementation-spec/SKILL.md) | 寫交給其他模型照做的完整實作方案 | 任何專案 | 一 | — |
| 3 | [multi-agent-git-safety](multi-agent-git-safety/SKILL.md) | 多 session／多裝置共用 repo：自動開 worktree、推送前檢查、收尾、不用 stash | 任何 Git 專案 | 一 | — |
| 4 | [evidence-based-verification](evidence-based-verification/SKILL.md) | 證明真的修好：重現、真實輸入、反向檢查、核對正式環境 | 任何專案 | 一 | — |
| 5 | [remote-ops-commands](remote-ops-commands/SKILL.md) | 給使用者貼到別台機器的指令寫法與跨平台地雷 | 任何專案 | 一 | — |
| 6 | [gha-workflow-tests](gha-workflow-tests/SKILL.md) | 真的執行 workflow 的 shell 步驟、求值 `if:` 條件 | GitHub Actions | 二 | 2 支輔助程式＋測試 |
| 7 | [gha-scheduled-pipeline](gha-scheduled-pipeline/SKILL.md) | 排程誤點、自走鏈、「今天完成了沒」、併發鎖、發布門檻、警報 | 用 Actions 當排程 | 二 | — |
| 8 | [github-pages-static-publish](github-pages-static-publish/SKILL.md) | Pages 發布、容量守門、預先 gzip、發布後驗證 | GitHub Pages | 二 | 發布腳本 |
| 9 | [supabase-ops](supabase-ops/SKILL.md) | DDL、函式部署、唯讀查詢、RLS 陷阱、流量歸因 | Supabase | 二 | — |
| 10 | [data-pipeline-guardrails](data-pipeline-guardrails/SKILL.md) | 只增不刪、權威順序、完整資料、只補不刪的還原 | 有資料管線 | 二 | — |
| 11 | [ai-cli-headless-worker](ai-cli-headless-worker/SKILL.md) | 服務程式呼叫 Claude／Codex CLI 並備援 | AI CLI 當後端 | 三 | — |
| 12 | [deployed-component-version-gate](deployed-component-version-gate/SKILL.md) | 常駐元件的程式指紋、版本握手、重建流程 | 有獨立部署的元件 | 三 | — |
| 13 | [legacy-js-behavior-tests](legacy-js-behavior-tests/SKILL.md) | 大型單檔 JS 的行為測試、手機背景暫停 | 舊式 JS 前端 | 三 | — |
| 14 | [single-source-formulas](single-source-formulas/SKILL.md) | C# 公式產生 JS 與 SQL，加一致性測試 | .NET＋JS／SQL | 三 | — |
| 15 | [encrypted-backup-restore-drill](encrypted-backup-restore-drill/SKILL.md) | 公開 repo 的加密備份、每週還原演練、歷史清理 | 要備份資料庫 | 三 | — |
| 16 | [ui-mockup-first](ui-mockup-first/SKILL.md) | 改版面前先給樣板；表格與巢狀選單規則 | 有 UI 的專案 | 三 | — |

## 整理時實際驗證過的東西（2026-12-06）

| 項目 | 結果 |
|---|---|
| #1 pre-commit hook | 拋棄式 repo、macOS bash 3.2：只改程式被擋、`DOCS_OK=1` 放行、程式＋版本紀錄放行、只改文件放行、程式＋TODO 放行 |
| #6 workflow 輔助程式 | 10 項測試通過；比對 Invest 13 支 workflow（17 job、158 步驟），步驟數、111 段 run、36 個 id 與原版一致；原版漏讀的 29 個 `if:`（沒包 `${{ }}`）新版正確取出；5 種反向突變都轉紅 |
| #8 Pages 發布腳本 | 拋棄式 bare repo 8 種情境（正常、重複發布只留 1 commit、CNAME、超過上限不推、警告線、禁止規則、缺 index、沒有遠端） |
| #11 CLI 轉接腳本 | 參數含空白與中文、stdout／stderr／exit code 原樣轉出並記錄 |
| #12 Node 程式指紋測試 | 首次給指紋、填入後通過、CRLF→LF 仍通過、改非程式檔仍通過、改程式沒升版就失敗並提示下一版 |
| #13 舊式 JS 行為測試 | 範例程式原樣執行通過；兩種錯誤版本都轉紅；頂層初始化程式沒被執行 |
| #14 公式產生器 | .NET 10.0.302 編譯執行；C# 與產生的 JS 對同組輸入結果一致；SQL 字串正確 |
| #15 CMS 加密 | OpenSSL 3.6.3 加解密逐位元組相同、竄改即失敗；macOS 內建 LibreSSL 3.3.6 回 exit 0 但產生 OpenSSL 3 解不開的格式（已寫進 skill） |

其他 skill 是規則與流程，內容取自 Invest 專案已在正式環境運作的程式、文件與事故紀錄，沒有另外執行。

## 沒有收進來的

- **台股資料來源與已知的坑**（原清單 #17）：只有下一個專案也用台股資料才有用，而且每一條都要重新驗證；需要時再從 Invest 專案的 `Doc/` 與記憶整理。
- **只屬於 Invest 的東西**：project ref、網址、表名、workflow 參數、Worker 版本號、容量數字、權值股算法、Google Sheet 的範圍界線、各個 TODO 項目。
