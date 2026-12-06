---
name: supabase-ops
description: Supabase 專案的維運：用 Management API 套 DDL 與唯讀查詢、部署 Edge Function、token 經 stdin 傳入不進命令列、日常寫入帳號與 DDL 權限分開、RLS 擋住時回 0 列不報錯、pg_net 回應只留約 6 小時、免費方案暫停、Egress 與 Cached Egress 流量歸因、Log Query 額度。用在要建表或改 schema、部署函式、查正式資料庫、或 Supabase 用量／流量接近上限時。
---

# Supabase 維運

額度與 API 行為會變。下面每一條都標了最後驗證日，引用前先確認現況。

## 授權規則（先講好）

| 動作 | 能不能自己做 |
|---|---|
| 唯讀查詢（psql 包 `begin read only; … rollback;`、Management API 帶 `"read_only": true`） | 可以，不用先問 |
| 寫入資料、DDL、部署 Edge Function、改設定、改 secrets | 使用者在**當次對話**同意後才做 |
| 查 log 端點（吃額度） | 先講好次數，一次查完 |

能用本機程式碼、測試、git、公開 URL 回答的，優先用它們，不查正式庫。

## 機密處理

- token 與連線字串放在使用者的 shell 設定檔（例如 `~/.zshrc`），由使用者自己寫入；不貼進對話、不進 repo、不印出來。回報只說「有設定／沒設定」。
- 變數沒設定就停下來回報，不用假值繼續。
- token 一律**經 stdin 交給 curl**，不放進命令參數（命令參數會出現在程序列表與 shell 歷史）：

```bash
jq -Rs '{query: ., read_only: true}' query.sql > /tmp/query.json        # 寫入／DDL 時拿掉 read_only
printf 'header = "Authorization: Bearer %s"\n' "$SUPABASE_ACCESS_TOKEN" |
  curl -sS -K - -X POST "https://api.supabase.com/v1/projects/<project-ref>/database/query" \
    -H "Content-Type: application/json" \
    --data-binary @/tmp/query.json                                        # stdin 已被 token 佔用，body 走檔案
```

- 查 Vault 只查 `vault.secrets` 的 `name`，不碰 `vault.decrypted_secrets`。
- 憑證失效症狀：Management API 與 CLI 回 401／Unauthorized。請使用者到 Dashboard 的 Account → Access Tokens 重開一把，只換設定檔裡等號後的值。

## 帳號分工

- 日常寫入（排程、同步、備份）用一個**沒有 CREATE 權限**的資料庫角色，連線字串走 `SUPABASE_DB_URL`。
- DDL 走 Management API（以 `postgres` 身分執行），token 只用在這裡。不要為了方便把 DDL 權限給日常帳號。
- migration 寫進 repo 的 `db/NNN_名稱.sql`，結尾自我登記到 `schema_migrations` 一類的表；套用前取得同意。
- 部署 Edge Function：`supabase functions deploy <名稱> --project-ref <ref> --use-api`（CLI 直接讀環境變數的 token）；
  `supabase/config.toml` 保留各函式的 `verify_jwt`。部署後用 `GET /v1/projects/{ref}/functions/<名稱>` 核對 version、status、verify_jwt。
- **後端沒部署成功，就不發布依賴它的前端**（見 evidence-based-verification）。

## 已知的坑

| 症狀 | 原因 | 最後驗證 |
|---|---|---|
| 查某張表回 0 列，以為沒資料 | RLS 只開給特定角色；沒權限的角色查詢**回 0 列而不是錯誤**。改用有權限的身分（Management API `read_only`）再下結論 | 2026-10 |
| 排程呼叫函式的結果查不到 | `net._http_response`（pg_net 的回應）只保留約 6 小時，要當天查 | 2026-10 |
| 專案被暫停 | 免費方案一段時間（7 天）沒活動會暫停；排一個保活查詢 | 2026-08 |
| 連查 Management API 數十次後回應沒有 `result`，也沒有 `error` | 疑似限流。逐筆迴圈要檢查 `result` 存在，間隔約 2.5 秒 | 2026-11 |
| `pg_dump: server version mismatch` | 本機 pg_dump 比伺服器舊，裝相同或更新的 major 版 | 2026-08 |
| 本機 `psql` 找不到 | macOS 的 Homebrew `libpq` 不在 PATH，用完整路徑（例如 `/opt/homebrew/opt/libpq/bin/psql`） | 2026-10 |
| Dashboard 內部用量 API 用 token 呼叫回 401 | 那些是 Dashboard 專用；要看逐日用量就開 Dashboard 頁面 | 2026-11 |

## 流量（Egress）歸因

講流量時，**每一項都標明是哪個計費項目**（Dashboard 上的名稱：Egress、Cached Egress、Storage…），原因與對策一對一配對。

實際查出來的大宗（2026-11，不是使用者、也不是前端功能，而是自家自動化）：
- **透過 Shared Pooler（Supavisor）的連線也算 Egress**：CI 每輪讀回整張表、export 讀了沒人用的大欄位、pg_dump。
- **Cached Egress 的大宗是 CI 自己下載自己的檔案**：HTTP 客戶端沒開自動解壓、診斷用的 curl 做完整 GET（改用 `-I`）。
- 修正方向：在記憶體裡已有的資料直接用，不再讀回資料庫；只查需要的欄位與列數；備份排除可以重建的衍生表；清單類查詢加節流。
- **省流量只能改表示法，不能砍資料**（不能只送前 N 筆）。

查證工具（依成本由低到高）：
1. Dashboard 的 Usage 頁（逐日圖表，UTC 日）。
2. `pg_stat_statements`（在 `extensions` schema；只有呼叫次數與列數，沒有位元組；前 150 字相同的查詢會被合併，比對要用 queryid）。
3. CI 的 log。
4. log 端點：`GET /v1/projects/{ref}/analytics/endpoints/logs?sql=…&iso_timestamp_start=…&iso_timestamp_end=…`（2026-11 實測）。
   **每查一次約吃 1 GB「Log Query」額度**（免費方案每期 100 GB），縮短時間範圍也一樣；每次只回一天。
   曾經逐日迴圈查了約 180 次，把整期額度用掉 1.8 倍。**規則：不准迴圈逐日查，先講好次數（每期 ≤ 20 次）。**

## 檢查清單

- [ ] 授權範圍符合上表
- [ ] token 走 stdin、沒印出、沒進 repo
- [ ] 查到 0 列時確認不是 RLS 遮蔽
- [ ] DDL 已寫進 `db/` 並自我登記
- [ ] 函式部署後核對 version 與 verify_jwt
- [ ] 前端在後端驗證後才發布
- [ ] 流量回覆標明計費項目
