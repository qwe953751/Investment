# 跨專案重用

Claude 與 Codex 接到新增或改寫功能的需求時，先查現成模板，沒有適用的模板才搜尋帳號下其他 repo。只要方案時也先查，等到開始實作才加入模板。
這不是 skill（沒有 `SKILL.md`）：規則要每個 session 都載入，所以裝在全域指令檔。

| 檔案 | 用途 |
|---|---|
| `pointer.md` | 寫進全域指令的指引，所有電腦、Claude 與 Codex 都用同一份 |
| `rule.md` | 完整規則，由 `template.mjs` 在個人專案裡印出來 |
| `owner.mjs` | 帳號限制，見下方 |
| `install.mjs` | 寫入 `~/.claude/CLAUDE.md` 與 `~/.codex/AGENTS.md`，只改標記之間的內容，可重複執行 |
| `template.mjs`、`templates/` | 印出規則、列出與加入模板，不覆蓋既有檔案 |
| `reuse.mjs` | 搜尋帳號下所有 repo 的預設分支（不含 fork 與已封存），鏡像放在 `~/.cache/reuse-search` |

## 帳號限制

同一個 AI agent 可能同時用在個人專案與公司專案，所以工具自己會檢查目前專案的 Git 遠端，不靠 agent 判斷：

| 遠端 | 動作 |
|---|---|
| 屬於 `qwe953751` | 可以使用 |
| 屬於其他帳號或公司 | 一律拒絕，`--personal` 也沒有用 |
| 還沒設定 | 拒絕並要求 agent 先問使用者，確認是個人專案才加 `--personal` |
| Git 無法執行或讀取遠端失敗 | 回報 Git 錯誤並以狀態碼 `5` 跳過重用。確認 Git 能正常讀取後才重新檢查 |

搜尋來源固定是 `qwe953751`，與 `gh` 登入哪個帳號無關。這只限制這套工具，不限制 agent 讀取電腦上的其他資料夾。

## 安裝

需要 Node.js 20.12 以上、Git，以及已登入的 GitHub CLI（`gh auth status`）。在 Investment 主資料夾（不是 worktree）執行：

```bash
node Skill/cross-project-reuse/install.mjs
```

指引會指向這個資料夾。之後 `git pull` 就會更新工具、模板與完整規則；`pointer.md` 有改或資料夾搬位置時，再執行一次安裝。

## 新增模板

第二次用到同一個功能時才整理。建立 `templates/<名稱>/template.json` 與 `files/`：去掉原專案專屬內容，會變的名稱寫成 `__參數__`（大寫），接線步驟寫進 `next`。加入後要通過目標專案的型別檢查與測試。

`node --test Skill/cross-project-reuse/` 會檢查工具與所有模板。

## 為什麼不用其他做法（2027-01-02 實測，Claude Opus 5.5，每種 1～2 次）

| 做法 | 登入＋核准 | 照片壓縮 |
|---|---|---|
| 不查，從頭寫 | $0.27、$0.38 | $0.17、$0.18 |
| 搜尋後讀完再改 | $0.80 | $0.38 |
| 複製舊檔再改 | $0.78、$0.97 | $0.40 |
| 模板 | $0.21、$0.23 | $0.16 |

GitHub 程式碼搜尋當天只查得到 Investment，Outfit 與 AestheticMedicine 都是 0 筆且沒有提示，所以不用它。
