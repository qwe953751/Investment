---
name: deployed-component-version-gate
description: 解決「repo 已修好，常駐元件（背景 Worker、LaunchAgent、Windows 排程、桌面程式）還在跑舊版」：對元件原始碼算程式指紋，測試要求程式一改就升版；元件回報版本，前端或伺服器偵測到舊版就警告；重建流程與用啟動訊息核對版本。用在專案有不隨網站發布自動更新的元件、或改到那些元件的程式碼時。
---

# 獨立部署元件的版本門檻

## 為什麼

常駐在各台機器上的元件（自包含執行檔、LaunchAgent、Windows 工作排程）**不會跟著網站或 CI 發布更新**。不重建就會出現「repo 已修好、正式環境還在跑舊版」。
實際事故：
- 一個舊版 Worker 用 2 秒輪詢跑了兩天半，燒掉整期 88% 的雲端函式額度。
- 公司那台沒重建，修正對使用者無效，使用者以為修壞了。

人會忘記重建，所以把它變成**測試失敗**與**畫面警告**。

## 1. 版本號與程式指紋

- 元件有一個版本常數（例如 `WorkerVersion.Current = 5`），和它對話的另一端（網站前端、API）也有一份「要求的版本」。
- 測試一：兩邊的版本常數相同。
- 測試二：對元件的原始碼目錄算 SHA-256 指紋，和測試裡記錄的指紋比對；不同就失敗，**失敗訊息直接給下一個版本號與新指紋**，讓人照抄。
  - 排除版本檔本身（升版改的就是它，算進去會讓指紋永遠差一步）。
  - 換行統一成 `\n`（Windows 取出的 CRLF 才會得到同一個指紋）。
  - 依相對路徑（`/` 分隔）用序數比較排序。
  - 只能「指紋與版本一起改」：只改指紋會讓網站察覺不到舊版。

### .NET（xUnit）

```csharp
using System.Security.Cryptography;
using System.Text;

public sealed class WorkerVersionTests
{
    private const int RecordedVersion = 5;
    private const string RecordedFingerprint = "<sha256>";

    [Fact]
    public void Worker程式變更時必須升版()
    {
        var actual = ComputeFingerprint(FindRepositoryRoot());
        var next = WorkerVersion.Current == RecordedVersion ? RecordedVersion + 1 : WorkerVersion.Current;
        Assert.True(actual == RecordedFingerprint && RecordedVersion == WorkerVersion.Current,
            $"Worker 程式和記錄的 v{RecordedVersion} 不一致。改了這些程式，每台 Worker 都必須重建："
            + $"把 WorkerVersion.Current 與前端的 WORKER_VERSION 改成 {next}，"
            + $"再把本測試的 RecordedVersion 改成 {next}、RecordedFingerprint 改成 \"{actual}\"。");
    }

    private static string ComputeFingerprint(string root)
    {
        var directories = new[] { Path.Combine(root, "src", "Worker") };   // 元件的原始碼目錄
        var builder = new StringBuilder();
        foreach (var file in directories
            .SelectMany(d => Directory.EnumerateFiles(d, "*.cs", SearchOption.AllDirectories))
            .Where(f => Path.GetFileName(f) != "WorkerVersion.cs")
            .Select(f => (Full: f, Relative: Path.GetRelativePath(root, f).Replace('\\', '/')))
            .OrderBy(f => f.Relative, StringComparer.Ordinal))
        {
            builder.Append(file.Relative).Append('\n');
            builder.Append(File.ReadAllText(file.Full).ReplaceLineEndings("\n")).Append('\n');
        }
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(builder.ToString()))).ToLowerInvariant();
    }

    private static string FindRepositoryRoot()
    {
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d is not null; d = d.Parent)
            if (File.Exists(Path.Combine(d.FullName, "<方案檔>.sln"))) return d.FullName;
        throw new InvalidOperationException("找不到 repo 根目錄。");
    }
}
```

（改寫自 Invest 專案正式使用中的 `OcrWorkerVersionTests`。）

### Node（node:test，需要 Node 20.11+）

2026-12-06 實測：第一次執行失敗並給出指紋 → 填入後通過 → 只把 CRLF 改成 LF 仍通過 → 改非程式檔仍通過 → 改程式沒升版就失敗並提示改成下一版。

```js
import assert from 'node:assert/strict';
import { createHash } from 'node:crypto';
import { readdirSync, readFileSync, statSync } from 'node:fs';
import { join, relative, sep } from 'node:path';
import test from 'node:test';
import { WORKER_VERSION } from '../worker/version.mjs';

const RECORDED_VERSION = 5;
const RECORDED_FINGERPRINT = '<sha256>';
const root = join(import.meta.dirname, '..');

function* walk(directory) {
    for (const name of readdirSync(directory)) {
        const path = join(directory, name);
        if (statSync(path).isDirectory()) yield* walk(path); else yield path;
    }
}

function fingerprint(directories, include = /\.(m?js|ts)$/, exclude = /(^|\/)version\.mjs$/) {
    const files = directories.flatMap(d => [...walk(join(root, d))])
        .map(full => ({ full, relative: relative(root, full).split(sep).join('/') }))
        .filter(f => include.test(f.relative) && !exclude.test(f.relative))
        .sort((a, b) => (a.relative < b.relative ? -1 : a.relative > b.relative ? 1 : 0));
    const hash = createHash('sha256');
    for (const f of files) hash.update(`${f.relative}\n${readFileSync(f.full, 'utf8').replace(/\r\n?/g, '\n')}\n`);
    return hash.digest('hex');
}

test('Worker 程式變更時必須升版', () => {
    const actual = fingerprint(['worker']);
    const next = WORKER_VERSION === RECORDED_VERSION ? RECORDED_VERSION + 1 : WORKER_VERSION;
    assert.ok(actual === RECORDED_FINGERPRINT && WORKER_VERSION === RECORDED_VERSION,
        `Worker 程式和記錄的 v${RECORDED_VERSION} 不一致：把 WORKER_VERSION 改成 ${next}，` +
        `本測試的 RECORDED_VERSION 改成 ${next}、RECORDED_FINGERPRINT 改成 '${actual}'，並重建每一台 Worker。`);
});
```

## 2. 版本握手

- 元件在啟動訊息、心跳或註冊資料裡**帶上版本**（例如平台字串 `Worker v5 · Microsoft Windows 10.0.19044`）。
  加版本時注意既有的比對規則（例如用 `/windows/i` 判斷平台、欄位長度上限）不能被破壞，寫測試盯著。
- 網站或伺服器把工作交給某台元件前比對版本；舊版就在畫面上顯示**黃色警告**（提醒，不是可以略過的理由）。

## 3. 重建流程

- **先推送、再重建**：在主資料夾 fast-forward 到剛推的 commit（主資料夾有未提交的檔案就停下回報）。
  作業系統排程若指向主資料夾的腳本或發布目錄，在 worktree 裡重建會把新產物放進 worktree，排程照跑舊版。
- **Windows 工作排程器**：執行中的 EXE 會被鎖住無法覆寫，排程又會定時補啟動：

```powershell
Disable-ScheduledTask -TaskName '<名稱>' | Out-Null
Stop-ScheduledTask -TaskName '<名稱>'
try { & .\scripts\<發布腳本>.ps1; if ($LASTEXITCODE -ne 0) { throw '發布失敗' } }
finally { Enable-ScheduledTask -TaskName '<名稱>' | Out-Null; Start-ScheduledTask -TaskName '<名稱>' }
```

- **macOS LaunchAgent**：發布到固定位置（例如 `~/Library/Application Support/<App>/<元件>`），記下發布時的 commit（例如寫一個 `PUBLISHED_COMMIT` 檔），再 `launchctl bootout` ＋ `bootstrap` 重載。
- 每一台都要做；把「哪幾台、各自怎麼重建」寫進 AGENTS.md，改到元件程式時 push 完還沒結束。

## 4. 用啟動訊息核對版本

不要只看「排程是 Running」「服務已啟動」。看元件自己印的啟動訊息含不含「v{目前版本}」與發布的 commit；沒有版本字樣的就是加入這個機制之前的舊版。

## 檢查清單（改到元件程式時）

- [ ] 版本常數兩邊一起 +1，指紋更新
- [ ] push 後主資料夾 fast-forward
- [ ] 每一台都重建
- [ ] 每一台的啟動訊息都含新版本
- [ ] 畫面上的舊版警告消失
