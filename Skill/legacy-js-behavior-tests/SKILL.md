---
name: legacy-js-behavior-tests
description: 為沒有模組化的大型單檔前端 JS（數萬行的 site.js／app.js）寫「跑真正程式碼」的行為測試：用標記字串切出區段、放進 node:vm 執行，配上假 fetch、虛擬計時器、假 document.hidden，重現手機切到別的 App 再回來、斷線、逾時等情境；附手機背景暫停的設計規則與真實瀏覽器冒煙驗證。用在修改舊式前端的非同步流程（上傳、輪詢、重試、逾時），或要重現「手機上才會發生」的問題時。
---

# 大型單檔 JS 的行為測試

不重構成模組也能測：從原始檔切出要測的那一段，在 `node:vm` 裡執行**真正的程式碼**，只把網路、計時器、畫面換成假的。
實例：用這個方法重現「手機上傳後切到別的 App，前端自己取消了伺服器上的工作」，寫了 27 項測試；還順便抓到一個從沒人跑過的分支裡的作用域錯誤（`.finally` 丟 ReferenceError、Promise 永不結束）。

**驗證紀錄（2026-12-06）：** 把下面三段程式原樣接成一個測試檔，對一支含 `sleep`／`waitForVisible`／`pollJob` 與頂層初始化程式的小型舊式 JS 執行：正確版通過；
改成「失敗就取消」與「背景也每秒重試」兩種錯誤版本都會轉紅；頂層的初始化程式沒有被切進來執行。

## 1. 切出程式碼

```js
import assert from 'node:assert/strict';
import fs from 'node:fs';

const site = fs.readFileSync(new URL('../public/site.js', import.meta.url), 'utf8');

/** 單一函式：從行首的 `function name(` 到第一個行首的 `}`。 */
function sourceOf(name) {
    const match = new RegExp(`^(?:async )?function ${name}\\(`, 'm').exec(site);
    assert.ok(match, `找不到 ${name}。`);
    const end = site.indexOf('\n}\n', match.index);
    assert.ok(end > 0, `${name} 沒有在行首結尾的大括號。`);
    return site.slice(match.index, end + 2);
}

/** 一段連續區段：從起點字串到終點字串（不含終點）。 */
function sliceBetween(startMarker, endMarker) {
    const start = site.indexOf(startMarker);
    const end = site.indexOf(endMarker, start);
    assert.ok(start >= 0 && end > start, `找不到區段 ${startMarker}。`);
    return site.slice(start, end);
}
```

- 不要用「找到第一個 `{` 再配對括號」：參數有預設值或解構時會抓錯。
- 切完先確認區段裡**沒有會執行的頂層敘述**（呼叫 API、操作 DOM），只有宣告與事件接線。
- 起點與終點選穩定的字串（常數宣告、固定註解），並在測試失敗訊息寫出找不到哪一個。

## 2. 虛擬時間、假網路、假可見性

```js
import vm from 'node:vm';

function createHarness(sources, { hidden = false, routes = () => ({ status: 200, body: {} }) } = {}) {
    const clock = { now: 1_800_000_000_000 };
    const timers = new Map();
    const listeners = { window: new Map(), document: new Map() };
    const calls = [];
    let nextTimerId = 1;

    const on = target => (name, callback) => {
        if (!listeners[target].has(name)) listeners[target].set(name, new Set());
        listeners[target].get(name).add(callback);
    };
    const off = target => (name, callback) => listeners[target].get(name)?.delete(callback);
    const addTimer = (callback, ms, interval) => {
        const id = nextTimerId++;
        timers.set(id, { id, at: clock.now + Math.max(0, ms ?? 0), callback, interval });
        return id;
    };

    const window = {
        setTimeout: (callback, ms) => addTimer(callback, ms, null),
        clearTimeout: id => timers.delete(id),
        setInterval: (callback, ms) => addTimer(callback, ms, ms),
        clearInterval: id => timers.delete(id),
        addEventListener: on('window'),
        removeEventListener: off('window')
    };
    const document = { hidden, addEventListener: on('document'), removeEventListener: off('document'),
        querySelector: () => null, getElementById: () => null };

    class FakeDate extends Date {
        constructor(...args) { super(...(args.length ? args : [clock.now])); }
        static now() { return clock.now; }
    }

    async function fakeFetch(url, init = {}) {
        const index = calls.length;
        calls.push({ url: String(url), method: init.method ?? 'GET', at: clock.now });
        const step = routes(String(url), init, index);
        if (step.drop) throw new TypeError('Load failed');            // 斷線、頁面被凍結時的樣子
        return new Response(JSON.stringify(step.body ?? {}), {
            status: step.status ?? 200, headers: { 'Content-Type': 'application/json' } });
    }

    const context = {
        window, document, Date: FakeDate, fetch: fakeFetch, Response, Headers, URL, AbortController, console,
        setTimeout: window.setTimeout, clearTimeout: window.clearTimeout,
        localStorage: (() => { const m = new Map(); return { getItem: k => m.get(k) ?? null, setItem: (k, v) => m.set(k, String(v)), removeItem: k => m.delete(k) }; })()
    };
    vm.createContext(context);
    vm.runInContext(sources.join('\n'), context);

    async function settle() {
        for (let round = 0; round < 3; round++) await new Promise(resolve => setImmediate(resolve));
    }

    /** 虛擬時間往前推 ms：依到期順序逐一執行計時器，每次之後讓 microtask 跑完。 */
    async function advance(ms) {
        const target = clock.now + ms;
        await settle();
        for (;;) {
            let due = null;
            for (const timer of timers.values()) if (timer.at <= target && (!due || timer.at < due.at)) due = timer;
            if (!due) break;
            clock.now = Math.max(clock.now, due.at);
            if (due.interval === null) timers.delete(due.id); else due.at = clock.now + due.interval;
            due.callback();
            await settle();
        }
        clock.now = target;
        await settle();
    }

    function setHidden(value) {
        document.hidden = value;
        for (const callback of [...(listeners.document.get('visibilitychange') ?? [])]) callback();
    }

    return { context, clock, calls, timers, advance, settle, setHidden, run: code => vm.runInContext(code, context) };
}
```

- 測試要讀寫的全域狀態放在 `context` 的屬性上；程式裡對頂層 `let`／`var` 的賦值，從 `context` 讀得回來。
- 不想跑的相依函式，在 `runInContext` 之後直接覆寫成空實作（`context.wakeServer = async () => {}`）。
- 用 `trackSettled(promise)` 一類的小工具記錄 Promise 是否已結束，才測得出「永遠不結束」。

## 3. 範例：手機切走時斷線，回前景後要接著輪詢，不能取消

```js
import test from 'node:test';

test('背景時斷線：等回前景再重試，不取消伺服器工作', async () => {
    let attempt = 0;
    const h = createHarness([sourceOf('sleep'), sourceOf('waitForVisible'), sourceOf('pollJob')], {
        routes: url => url.includes('cancel') ? { status: 200 }
            : ++attempt === 1 ? { drop: true } : { status: 200, body: { done: true, value: 42 } }
    });
    h.setHidden(true);
    const result = h.run("pollJob('job-1')");
    await h.advance(60_000);                       // 背景一分鐘：不應該一直重試
    assert.equal(h.calls.length, 1);
    h.setHidden(false);                            // 回到前景
    await h.advance(5_000);
    assert.equal((await result).value, 42);
    assert.ok(!h.calls.some(call => call.url.includes('cancel')), '不可以取消伺服器上的工作');
});
```

## 4. 手機背景暫停的設計規則

使用者在手機上送出長時間的工作（上傳、AI 辨識）後**會立刻切到別的 App**。iOS 會凍結頁面、中斷連線。

- **不用 `setInterval`**：凍結的分頁回來後不會補跑，行為難以預測；改用遞迴 `setTimeout`。可以寫一個測試掃描原始檔，出現 `setInterval(` 就失敗。
- **逾時只算前景時間**：牆上時間的逾時會把背景時間算進去，回來就直接判逾時；到期前再查一次狀態。
- **暫時性錯誤（斷線、5xx、429）只重試，不取消伺服器端的工作**；背景時等回前景再重試，前景時退避重試。
- 備援流程（例如改走本機的次佳方法）**等回前景才開始**，並在畫面上寫出原因。
- 驗收手機流程時，**必測「送出後切到別的 App 30～60 秒再回來」**。使用者回報「又走備援了」時，先問當時有沒有切 App、是不是行動網路。

## 5. 反向檢查與事故重現

- 把修好的檔案複製到暫存區，用腳本逐項把修正改回舊行為，跑新測試，至少一項要轉紅；最後還原。
- 事故重現：把舊版原始檔（`git show <舊 commit>:public/site.js`）放進同一個假環境跑同一情境，把請求序列印出來當證據。
- 如果其他語言的測試會用字串比對這個 JS 檔（例如檢查某個函式呼叫存在），改字串後要跑完整測試套件。

## 6. 真實瀏覽器冒煙驗證

單元測試之後，在真的瀏覽器跑一次：
- 用 DevTools 或自動化工具執行 JS：直接改頂層變數、覆寫 `window.fetch`、用 `Object.defineProperty(document, 'hidden', { configurable: true, get: () => true })` 加 `document.dispatchEvent(new Event('visibilitychange'))` 模擬切 App。
- 上傳要給真的 `new File([...], 'x.png')`；假物件會讓 `FormData.append` 丟 TypeError，被誤當成程式 bug。
- 收尾還原全域狀態、`delete document.hidden`。
- 預覽伺服器要服務**你正在改的那份檔案**（worktree 裡的），不是主資料夾的舊檔；必要時自己開 `python3 -m http.server <埠> --bind 127.0.0.1 --directory <目錄>`，驗完關掉。
