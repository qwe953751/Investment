---
name: encrypted-backup-restore-drill
description: 把資料庫備份放進公開（或不完全可信的）git repo 時的做法：CI 只拿公開憑證、用 OpenSSL CMS AES-256-GCM 加密全部 SQL；完整性清單；每個營運週期只備份一次；每週把最新備份還原到用完即丟的 postgres 容器演練；正式還原只補不刪；私密表不進備份；清理已外洩的 git 歷史；金鑰外洩處置。用在設計或修改資料庫備份、備份放在公開位置、或發現備份裡有不該公開的東西時。
---

# 加密備份與還原演練

## 為什麼要全部加密

實例：原本只打算加密幾張私密表，後來在公開的 SQL 裡發現**某個函式定義寫死了一把仍有效的服務金鑰**。
SQL 不只有資料列，還有函式、觸發器、預設值，只加密部分表一定會漏。所以**整份 SQL 都加密**。

另外：
- 用一般寫入帳號（沒有 bypass RLS）做備份，被 RLS 遮蔽的表會變成 **0 列而不報錯**，備份看起來成功、其實是空的。
  受保護的表另外用一個「只有 SELECT、沒有 BYPASSRLS、沒有寫入權」的專用角色匯出，並逐表比對列數。
- 排程「成功」不代表有備份：曾經三場排程都 success，但備份 job 因為條件被 skipped，最後一份備份停在五天前。

## 1. 金鑰

| 東西 | 放哪裡 |
|---|---|
| 收件者憑證（公開） | repo 裡（例如 `scripts/backup-recipient.pem`）；CI 只用它加密 |
| 私鑰 | 受控機器的 repo 外資料夾（0700，檔案 0600）；另外安全保管一份 |
| 還原演練用的私鑰 | CI secret，只交給隔離的還原 job；那個 job 沒有正式資料庫連線 |

- 私鑰遺失就解不開歷史備份。不貼進對話、log、commit。
- 其他電腦 `git pull` 不會因此取得解密能力。

```bash
# 產生金鑰對（只做一次，在受控的機器上）
umask 077
openssl req -x509 -newkey rsa:4096 -nodes -keyout backup-key.pem -out backup-recipient.pem -days 3650 -subj "/CN=backup-recipient"

# 加密（CI；只需要公開憑證）
gzip -c dump.sql | openssl cms -encrypt -aes-256-gcm -binary -outform DER -out 2026-01-01.backup.cms backup-recipient.pem

# 解密（還原演練 job 或本機）
openssl cms -decrypt -binary -inform DER -inkey backup-key.pem -in 2026-01-01.backup.cms | gunzip > dump.sql
```

**必須用 OpenSSL 3.x。** 2026-12-06 實測：OpenSSL 3.6.3 加密→解密逐位元組相同，竄改一個位元組時解密失敗（GCM 有驗證）；
**macOS 內建的 `/usr/bin/openssl`（LibreSSL 3.3.6）指定 `-aes-256-gcm` 也回 exit 0，但產生的是 `envelopedData` 而不是 `authEnvelopedData`，OpenSSL 3 解不開。**
所以：工具路徑可設定（例如 `OPENSSL` 環境變數），並且**加密後立刻解密一次核對**，不要相信 exit 0。

## 2. 備份格式

- `YYYY-MM-DD.backup.cms`：加密的 gzip JSON，含 SQL（可以分「一般資料」與「受保護表」兩部分）、逐表的來源列數。
- `YYYY-MM-DD.backup.json`：**明文的完整性清單**，只有日期、時間、檔案大小、SHA-256、逐表列數、排除清單；不含任何資料。
- 一致性：開一個唯讀 `REPEATABLE READ` 交易並匯出 snapshot（`pg_export_snapshot()`），所有 `pg_dump --snapshot` 與列數統計都用同一個時間點，避免跨表錯配。
- 解密內容只存在 0700 暫存目錄或記憶體；全部匯出與驗證成功才寫入密文，清單最後才替換。
- 錯誤處理：資料庫工具的原始錯誤可能含資料列或連線字串，**不送進 CI log**，只印「哪個工具、exit 幾」。
- 不備份：可以從原始來源重建的快取表、衍生表（見 data-pipeline-guardrails）、私密表（整張排除，維護一份清單）。
- 輪替（GFS）：例如最近 5 份、每週 4 份、每月 6 份；密文與清單同步保留或刪除。

## 3. 排程

- **每個營運週期只備份一次**（例如台北 18:00 到隔天 18:00）。開始前檢查：日期最新的那份清單通過驗證、而且時間落在本週期內，就略過。
  - 只看最新的一份；它壞了就當作沒有，不退回去相信更舊的。
  - 任何判斷不出來的情況（檔案壞、缺欄位、時間沒時區、程式出錯）都當成沒有，照常備份：多做一次的代價遠小於漏掉一次。
  - 備份程式自己的單元測試排在這個判斷之前；判斷壞成「永遠回報已備份」時，測試會先擋下。
- 不要用日曆日判斷：晚到的排程常在凌晨才來，會先做掉「當天」的備份，當晚的完整流程反而被略過。
- 日期只在開始時讀一次，往後傳（見 gha-scheduled-pipeline）。
- 加一個「強制重做」的手動參數。
- 警報只能由「這一輪親自確認遠端有有效備份」解除：推送後重新 fetch，核對遠端 blob 與本機一致、清單驗證通過。

## 4. 每週還原演練

```yaml
on:
  schedule:
    - cron: '0 0 * * 0'      # 選一個沒有其他流程在跑的時間
  workflow_dispatch:
jobs:
  restore:
    runs-on: ubuntu-latest
    timeout-minutes: 15
    steps:
      - uses: actions/checkout@v4
      - uses: actions/checkout@v4
        with: { ref: data, path: data }
      - name: 核對完整性、時效並解密
        env:
          BACKUP_DECRYPT_KEY: ${{ secrets.BACKUP_DECRYPT_KEY }}
        run: |
          umask 077
          key="$RUNNER_TEMP/backup-key.pem"
          printf '%s' "$BACKUP_DECRYPT_KEY" > "$key"
          trap 'rm -f "$key"' EXIT
          # 挑最新清單；超過 96 小時或時間在未來就失敗；核對 SHA-256；解密；逐表列數與清單一致
      - name: 起一個拋棄式資料庫
        run: docker run -d --name restoretest -e POSTGRES_PASSWORD=restoretest postgres:17
      # psql 用容器裡的，版本才對得上 dump（runner 內建的 client 可能太舊，看不懂新指令）
      - name: 還原並逐表比對列數
        run: <依 pre-data → data → post-data 的順序載入；外鍵與觸發器在資料之後建立>
```

- 還原目標是當場開、跑完就丟的容器，碰不到正式資料庫。
- 依 pg_dump 的 pre-data → 全部 data → post-data 合併載入：先載資料再建外鍵與觸發器，避免觸發器在還原時對外發通知。不移除外鍵、不忽略 SQL 錯誤。
- 驗證：受保護表逐張列數等於清單；被排除的表必須是空的或不存在。
- 依賴外部 schema（例如 Supabase 的 `auth`）的 dump，演練環境要先建好最小的替身（只有 UUID 表與需要的函式，沒有密碼或 token）。曾經連續六次演練失敗都沒人發現，第一個錯誤就是缺 `auth` schema。
- 演練失敗要亮警報；只有真正還原成功才解除。

## 5. 正式還原

- 永遠人工：先解密、產生差異報告（缺哪些列、哪些不同），使用者同意後**只補回缺少的列**。
- 不 `DROP`、不 `TRUNCATE`、不 `--clean`。
- 這份備份通常不是整個雲端專案的備份：登入憑證、Vault、Storage 檔案不在範圍內，寫清楚。

## 6. 清理已經公開的歷史

- 在**另建的隔離 bare clone** 用 `git-filter-repo` 改寫，只動資料 branch；腳本不自己 push。
- 改寫後逐個 commit 核對：備份目錄以外的 tree object 必須完全相同；每個改寫過的快照重新解密驗證。
- 推回遠端用精確的 `--force-with-lease=<branch>:<原 HEAD>`，拒絕覆蓋別人新推的 commit。
- 舊的 clone 與 worktree 不可再 merge 回遠端；先保留自己未確認的工作，再從新的遠端重新建立。
- branch 改寫清不掉第三方 clone、fork、GitHub 快取的舊 SHA；需要時聯絡 GitHub Support。
- **已外洩的金鑰一定要撤銷輪替**，不能只靠清理歷史。

## 檢查清單

- [ ] 整份 SQL 加密，CI 只有公開憑證
- [ ] 用 OpenSSL 3，加密後立刻解密核對
- [ ] 受保護表用專用唯讀角色匯出，逐表列數非零核對
- [ ] 清單明文只有中繼資料
- [ ] 原始錯誤不進 log
- [ ] 每週期一次、判斷不出來就照做
- [ ] 每週演練還原到拋棄式容器
- [ ] 正式還原只補不刪、需要人工同意
