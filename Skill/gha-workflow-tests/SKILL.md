---
name: gha-workflow-tests
description: 為 GitHub Actions workflow 寫「真的執行」的測試：用 Node 取出 YAML 裡的步驟，在跟 Actions 相同的 bash 參數下實際跑 run 腳本（含 GITHUB_OUTPUT／GITHUB_ENV），並對 if 條件在各種步驟結果組合下求值。用在新增或修改 workflow 的 shell 步驟、if 條件、發布門檻、守衛，或要證明「某步失敗時後面的發布不會執行」時。
---

# GitHub Actions workflow 測試

workflow 的 bug 通常只在正式 run 才現形：括號分組錯一個，測試失敗時網站照樣發布；shell 裡一個 `date` 跨午夜，備份找不到檔案。
只用字串比對（`assert.match(yaml, /if: .../)`）抓不到這些。這個 skill 讓測試**真的執行**步驟、**真的求值**條件。

## 附檔（複製到新專案的 `tests/helpers/`）

| 檔案 | 用途 |
|---|---|
| [workflow-steps.mjs](workflow-steps.mjs) | 取出 job、步驟、`if`、`run`、`env`、`with`；`runStep()` 用 Actions 的 shell 參數真的執行並收集 outputs |
| [workflow-expression.mjs](workflow-expression.mjs) | `${{ }}`／`if:` 求值器；`stepRuns()` 回答「這一步會不會執行」；`interpolate()` 做文字代換 |
| [workflow-helpers.test.mjs](workflow-helpers.test.mjs) | 輔助程式自己的測試（10 項）；複製後先跑一次 |

只用 Node 內建模組（需要 Node 20+；`import.meta.dirname` 要 20.11+）。縮排自動偵測（2 格、4 格、項目與 `steps:` 同欄都可以）。

**驗證紀錄（2026-12-06）：** 10 項測試通過；拿 Invest 專案 13 支真實 workflow（17 個 job、158 個步驟）比對原版輔助程式，步驟數、111 段 run 腳本、36 個 id 完全一致。
唯一差異是原版只認 `if: ${{ … }}`，遇到沒包 `${{ }}` 的 `if: always()` 會回傳 null（＝當成沒有條件）；新版正確取出（29 個步驟）。
Invest 專案自 2026-12-06 起改用這一份（`tests/helpers/`），全部 Node 測試 664/664 通過。
五種反向突變（不截斷 steps 後的欄位、預設 shell 加 pipefail、退回原版 if 解析、`&&` 不回傳運算元、字串比較分大小寫）都會讓測試轉紅。

## 寫法

### 1. 條件求值：在各種步驟結果組合下，這一步會不會執行

```js
import assert from 'node:assert/strict';
import test from 'node:test';
import { stepRuns } from './helpers/workflow-expression.mjs';
import { jobBlock, readWorkflow, stepBlock, stepIf } from './helpers/workflow-steps.mjs';

const workflow = await readWorkflow(new URL('../.github/workflows/deploy.yml', import.meta.url));
const job = jobBlock(workflow, 'build');
const runs = (name, context) => stepRuns(stepIf(stepBlock(job, name)), context);

/** 全部正常的情境；各測試再改它。 */
function scenario({ steps = {}, inputs = {}, event = 'workflow_dispatch', cancelled = false, failed = false } = {}) {
    return {
        inputs: { 'publish-only': true, ...inputs },
        github: { event_name: event },
        steps: { unit_tests: { outcome: 'success' }, ...Object.fromEntries(Object.entries(steps).map(([id, outcome]) => [id, { outcome }])) },
        status: { cancelled, failed }
    };
}

test('門檻：測試失敗時不發布', () => {
    assert.equal(runs('發布', scenario({ steps: { unit_tests: 'failure' }, failed: true })), false);
});

test('排程事件沒有 inputs（值是 null），要照完整流程處理', () => {
    const context = scenario({ event: 'schedule' });
    context.inputs = {};
    assert.equal(runs('回補資料', context), true);
});
```

- `status.failed` 代表「前面有步驟失敗」（`success()` 為 false）；`continue-on-error: true` 的步驟失敗時 outcome 是 `failure`、但不會讓 `failed` 變 true——情境要照這個規則設。
- 沒有狀態函式的 `if` 會被隱含加上 `success() &&`，`stepRuns()` 已處理。
- `schedule` 事件**不會套用 `workflow_dispatch` 的 default**，`inputs.x` 是 null；一定要測這個情境。

### 2. 真的執行 run 腳本

```js
import { runStep, stepBlock, jobBlock, readWorkflow } from './helpers/workflow-steps.mjs';

test('跨午夜：備份檔名用開始時讀到的日期', async () => {
    const step = stepBlock(jobBlock(workflow, 'backup'), '保存備份');
    const result = runStep(step, {
        context: { steps: { create: { outputs: { date: '2026-01-01' } } } },  // ${{ }} 代換用
        env: { PATH: `${fakeBin}:${process.env.PATH}` },                       // 假的 date、dotnet、gh
        cwd: tempRepo
    });
    assert.equal(result.status, 0, result.stderr);
    assert.equal(result.outputs.file, '2026-01-01.backup');
});
```

- 預設 shell 照 GitHub：沒寫 `shell` 是 `bash -e`（**沒有 pipefail**）；寫 `shell: bash` 才是 `bash --noprofile --norc -eo pipefail`。
- 外部指令用「假執行檔」取代：在暫存資料夾放一支 `date`／`dotnet`／`gh` 的 bash 腳本，記下參數、回固定輸出，接到 PATH 最前面。
- git 相關步驟在暫存資料夾 `git init` 一個拋棄式 repo，不要碰真的 repo。
- Windows 上跳過（`{ skip: process.platform === 'win32' && '…' }`），CI 用 Linux 跑。

### 3. 契約測試：多處必須一致的東西

workflow 讀不到程式碼裡的常數（例如分界時間、步驟名稱）。用測試把兩邊綁在一起：

```js
test('workflow 的 18:00 與程式的分界時間一致', async () => {
    const source = await readFile(new URL('../src/schedule.cs', import.meta.url), 'utf8');
    const hour = /DailyRefresh = new\(18, 0\)/.test(source);
    assert.ok(hour);
    assert.match(stepRun(stepBlock(job, '等到 18:00')), /date -d '18:00'/);
});
```

## 注意

- 輔助程式只處理一般 workflow 寫法；遇到不支援的結構（多行 env 值、`steps.*` 物件篩選、`hashFiles()`）會丟錯，不會默默算錯。
- `>` 摺疊是簡化版（連續行用空白接起、空行變換行）；`if:` 用摺疊寫多行條件沒有問題。
- 測試要能在 CI 跑：Node 測試應該成為發布門檻的一部分（見 gha-scheduled-pipeline）。只在 macOS 通過的測試（依賴 `/dev/stdout`、Homebrew 路徑）到 Linux 會失敗。
- 每個新測試都做反向檢查：把 workflow 改回舊寫法，測試要轉紅。
