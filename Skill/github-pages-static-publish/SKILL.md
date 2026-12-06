---
name: github-pages-static-publish
description: 把產生好的靜態網站發布到 GitHub Pages：orphan commit 整個覆蓋、機器人身分、.nojekyll 與 CNAME、推送前容量守門（Pages 1 GB 上限）、大型 JSON 預先 gzip 並在前端解壓、發布後核對分支與公開網址的版本（含 CDN 延遲）。用在建立或修改 Pages 發布流程、網站接近容量上限、或驗證「網站到底更新了沒」時。
---

# GitHub Pages 靜態站發布

## 附檔

[publish-gh-pages.sh](publish-gh-pages.sh)：通用發布腳本（相容 macOS bash 3.2）。2026-12-06 在拋棄式 bare repo 實測：
正常發布、重複發布仍只有 1 個 commit、CNAME 重建、超過上限中止且遠端不變、警告線、禁止規則中止、缺 index.html、不在 repo 又沒設遠端，共 8 種情境。

```bash
GH_PAGES_CNAME=example.com scripts/publish-gh-pages.sh publish/site
```

## 發布規則

1. **每次 orphan commit 整個覆蓋分支**，不保留歷史。快照動輒上百 MB，累積下去 clone 會失控；舊版用舊 commit 重新產生。
2. **commit 身分固定 `github-actions[bot]`**：公開 repo 的歷史訪客點得到，用本人已驗證的 email 會把 commit 連回真實帳號。
3. **加 `.nojekyll`**，否則底線開頭的檔案與資料夾會被 Jekyll 吃掉。
4. **有自訂網域就每次重建 `CNAME`**：orphan 快照會把它洗掉，網域設定跟著消失。
5. **發布交給 CI**，不要在本機產生後直接推：會繞過測試門檻，也可能推出過期的本機快照（產生到別的目錄時腳本照樣成功）。腳本把版本印出來，推錯才看得到。
6. 跨 repo 發布（Pages repo 在另一個帳號或組織）用只登記在目標 repo 的 **deploy key**，不用個人 PAT。

## 容量守門

- GitHub Pages 網站上限 **1 GB**（官方只寫「no larger than 1 GB」，保守照 10^9 bytes）。
- `actions/deploy-pages` **只檢查壓縮後的 artifact**：實例是網站 948 MB、artifact 只有 184 MB，超過上限之前沒有任何警告，等到超過那次才失敗。
- 所以推送前自己量「真正要推出去的內容」：預設 700 MB 警告、900 MB 中止，並列出各類別大小。
- 超過時看是誰撐大的再瘦身，**不要直接調高上限**。
- 量線上現況：

```bash
gh api "repos/<owner>/<repo>/git/trees/gh-pages?recursive=1" \
  --jq '{truncated, total: ([.tree[] | select(.type=="blob") | .size] | add)}'
```

  `truncated` 必須是 `false`，否則加總不完整。
- 加任何新類型的靜態檔之前先量；需要空間時只做**無損**瘦身（壓縮、位置陣列、去掉可推導的欄位），不砍資料筆數。

## 大型 JSON 預先 gzip

實例：排行檔佔網站 88%，改成預先 gzip 的 `.json.gz` 後網站從 948 MB 降到 265 MB（只剩 18.5%），內容逐位元組相同。

- GitHub Pages 對 `.gz` 以 `application/gzip` **原樣送出、不帶 `Content-Encoding`**，瀏覽器不會自動解壓，前端要自己解。
- 用 gzip 魔數判斷，這樣就算哪天中間有代理自動解壓也不會壞：

```js
async function decodeStaticJson(response) {
    const bytes = new Uint8Array(await response.arrayBuffer());
    if (bytes.length < 2 || bytes[0] !== 0x1f || bytes[1] !== 0x8b) {
        return JSON.parse(new TextDecoder().decode(bytes));
    }
    if (typeof DecompressionStream === 'function') {
        const stream = new Blob([bytes]).stream().pipeThrough(new DecompressionStream('gzip'));
        return JSON.parse(await new Response(stream).text());
    }
    const fflate = await loadGunzipFallback();   // 動態載入自帶的 fflate.min.js（MIT），給沒有 DecompressionStream 的舊瀏覽器
    return JSON.parse(new TextDecoder().decode(fflate.gunzipSync(bytes)));
}
```

- 逾時要包住解壓：大型檔案可能已收到 header，卻卡在 body 下載或解壓。
- 產生端用全新的空目錄輸出；舊的 `.json` 和新的 `.json.gz` 混在一起會讓容量翻倍（腳本用 `GH_PAGES_FORBID_REGEX` 擋）。
- 改格式前，在使用者實際會用的網路（公司網路可能擋特定副檔名）與瀏覽器（Safari、舊 iOS）各驗一次。
  命令列驗證要先解壓：`curl -sS "$URL" | gunzip | head -c 300`；直接在瀏覽器打開只會下載壓縮檔。

## 發布後驗證（Actions 綠燈不算數）

1. 發布紀錄的 commit 是剛推的那一個（`gh run view <id> --json headSha,conclusion`）。
2. 分支上的版本：`gh api "repos/<owner>/<repo>/contents/manifest.json?ref=gh-pages"`（內容是 base64）。
3. 公開網址的版本：`curl -sS "https://<網域>/manifest.json?verify=$(date +%s)"`。
4. 兩者一致才算完成。分支已更新但公開網址還是舊的，先當成 **CDN 延遲**（通常幾分鐘），等待後重試，不要重新發布。
5. 抽查公開的 JS 真的含這次的新字串，舊檔名應該是 404。
6. 若 Pages repo 屬於另一個組織，`gh api` 讀不到時回的是 **404 而不是權限錯誤**，不要誤判成「repo 不存在」。

## manifest 建議欄位

`version`（每次發布遞增，例如 Unix 秒）、`generatedAt`、資料的最新日期、檔案清單。前端用它判斷「有沒有新版」，驗證也靠它。
