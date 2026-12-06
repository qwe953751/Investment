---
name: multi-agent-git-safety
description: 多個 AI session、多台裝置（例如家裡 Mac 的 Claude 與公司 Windows 的 Codex）共用同一個 repo 時的 Git 安全流程：改檔前自動開獨立 worktree、推送前檢查遠端是否前進、收尾 fast-forward、不用 stash、還原不波及別人的修改。任何要修改 repo 檔案、commit、push、rebase 或還原檔案之前使用。
---

# 多 Agent／多裝置共用 repo 的 Git 安全流程

## 為什麼

實際發生過的事故：
- 兩個 session 在同一個資料夾工作。開工時 `git status` 是乾淨的，改到一半多出別人的檔案；對方照流程 `git add -A` 就會把我還沒完成的修改掃進它的 commit。
- 從共用資料夾建置常駐程式，把對方還沒完成的程式一起編了進去。
- 用 `git checkout -- <目錄>` 還原自己的實驗，順手把同目錄下別人尚未提交的兩個修改也還原掉了。
- `git stash` 清單累積了 5 筆，裡面有別的 AI 的半成品；pop 錯一筆就會把別人的半成品倒進來。

所以規則是：**不判斷有沒有別人，改檔一律在自己的 worktree。** 這比「發現有別人才切換」簡單，也不會漏判。

## 1. 開工：判斷自己在哪裡

```bash
git rev-parse --path-format=absolute --git-dir
git rev-parse --path-format=absolute --git-common-dir
```

- 兩者**不同** → 已經在 worktree 裡（App 開的或使用者指定的），直接在裡面做。
- 兩者**相同** → 在 repo 主資料夾，自動開新的 worktree（不用另外詢問）：

```bash
git fetch origin main
git worktree add -b <claude或codex>/<工作名稱> ../<repo>-worktrees/<工作名稱> origin/main
```

一定要帶 `--path-format=absolute`：在主資料夾的**子目錄**執行時，不帶的話一個回絕對路徑、一個回 `../.git`，會誤判成已在 worktree，結果直接改到主資料夾。

只讀的工作（查資料、讀文件、跑唯讀指令）不用開。

## 2. 新 worktree 的注意事項

- 沒有 build 產物（例如 .NET 的 `bin/`、`obj/`，Node 的 `node_modules/`）：第一次跑測試前先 restore／install。
- 被 `.gitignore` 的本機資料不會跟過來。需要時用**子 worktree** 取得，例如資料放在另一個 branch：
  `git worktree add --detach data origin/data`。
  **不要用符號連結**：`.gitignore` 寫 `data/`（結尾斜線）只忽略資料夾，名為 `data` 的符號連結會被 `git add -A` 加進 commit。
- AI 工具的 shell 若在 session 資料夾外會重設 cwd：每個指令自己 `cd`，或用 `git -C <路徑>`。

## 3. 修改與提交

- 修改、測試、commit 全在自己的 worktree。這裡只有自己的修改，所以可以 `git add -A`；
  若某些情況必須在共用資料夾提交，`git add` 一律明確列出檔案。
- commit 前檢查：

```bash
git diff --cached --check
git diff --cached --stat
git diff --cached --name-only   # 確認沒有非預期的檔案
```

- 不用 `git stash`。要暫存半成品就在自己的 branch 上 commit。
- 「暫時破壞再還原」（例如反向測試）時，只還原自己動過的那幾個檔案，或先 `cp` 備份再拷回；
  **不可 `git checkout -- <目錄>`**。還原前用 `cmp` 確認內容。
- 主資料夾裡任何未提交的檔案（不論是誰的）一律不碰、不放進自己的 commit。

## 4. 推送前

```bash
git fetch origin main
git log --oneline HEAD..origin/main   # 有輸出 = 別人已經推了新 commit
```

- 有輸出：`git rebase origin/main`，**對合併後的樹重跑全部測試**，確認是 fast-forward 再推。
- 推送：`git push origin HEAD:main`（需要使用者授權推送 main 時，先取得）。
- 推送或發布前，先看有沒有別人的部署／發布正在跑：發布流程通常發的是**整個 main**，
  在對方還沒上線時發布，等於替它把未驗證的改動推上正式環境。

```bash
gh run list --workflow <發布 workflow> --limit 5 --json databaseId,status,headSha,event,createdAt
```

  有進行中的 run 且 `headSha` 是別人剛推的 commit：等它成功、等它的文件 commit 也推上 main，再 rebase、重跑測試、推送、最後才發布。

## 5. 收尾

`git worktree remove` 要在主資料夾執行，不能在要刪的 worktree 裡：

```bash
git -C <主資料夾> status --short            # 必須是空的；不是空的就不動主資料夾，回報給使用者
git -C <主資料夾> merge --ff-only origin/main
git -C <主資料夾> merge-base --is-ancestor <branch> origin/main && echo 已併入
git -C <主資料夾> worktree remove ../<repo>-worktrees/<工作名稱>   # 有 data 子 worktree 時先移除它
git -C <主資料夾> branch -d <branch>
```

## 6. 例外：要在主資料夾執行的事

有些東西綁定主資料夾的路徑，例如作業系統排程指向主資料夾裡的腳本或發布目錄。
在 worktree 重建這類東西，新產物會放進 worktree，排程照跑舊版，worktree 刪掉後新產物也一起消失。
做法：先在 worktree 完成並推送 → 主資料夾 fast-forward（主資料夾不乾淨就停下回報）→ 在主資料夾重建。

## 7. commit 與 push 的時機

- 使用者說「要關機」「先暫停」「先到這邊」：主動把未提交的變更分成有意義的 commit；**不順手 push**，推送另外問。
- 沒有這個訊號、也沒被要求時，不要每做完一件小事就 commit。
- 使用者離家（換裝置）前，提醒 commit 並 push，否則接手的裝置看到的是舊的 main。
- 恢復工作時先 `git fetch`，讀其他裝置推上來的 diff 與版本紀錄再動手。
- `.git` 權限錯誤：先修正權限再重試；不要刪不確定來源的 `index.lock`，不要用 `reset --hard` 覆蓋工作內容。
