import assert from 'node:assert/strict';
import fs from 'node:fs';
import test from 'node:test';
import vm from 'node:vm';

const source = fs.readFileSync(new URL('../src/Invest.Web/Infrastructure/StaticSite/Assets/site.js', import.meta.url), 'utf8')
    .replaceAll('\r\n', '\n');
const slice = (from, to) => source.slice(source.indexOf(from), source.indexOf(to));

// MoM > 0 的代號，逐月一份（與 revenue_history 的查詢條件相同）。
const UP = {
    '2026-11-01': ['1111', '7765', '2222'],
    '2026-10-01': ['1111', '2222'],
    '2026-09-01': ['1111', '7765'],
    '2026-08-01': []
};

function harness({ fail = false } = {}) {
    const requests = [];
    const technicalRequests = [];
    const c = vm.createContext({
        state: { view: 'custom', customThreshold: 0 },
        missing: value => value === null || value === undefined,
        console: { warn() {} },
        supabase: {}, REVENUE_HISTORY_TABLE: 'revenue_history', REVENUE_REFRESH_MS: 900_000,
        eligibleMonthKey: () => '2026-11',
        customStatusMatches: () => true, customSearchMatches: () => true,
        current: null, expandedTicker: null, dates: ['2026-12-10', '2026-12-11'], intradaySummary: null, version: 1,
        isCustomIntradayView: () => c.state.customSource === 'intraday', decodeStaticJson: {},
        klinePeriodStart: (date, period) => period === 'month' ? date.slice(0, 7) : (date < '2026-12-14' ? '2026-12-07' : '2026-12-14'),
        async fetchJsonWithRetry(url, options, policy) { technicalRequests.push([url, policy.decode]); return c.technical; }, rankingCanRender: () => true, renderSummary() {}, renderTable() {},
        async fetchAllRows(table, select, query) {
            requests.push(query);
            if (fail) throw new Error('500');
            return UP[query.match(/month=eq\.([\d-]+)/)[1]].map(ticker => ({ ticker }));
        }
    });
    vm.runInContext(
        slice('const CUSTOM_SCREEN_RANGES', 'const state = {')
        + slice('function customScreenActiveCount', 'function renderCustomScreenStatus'), c);
    c.state.customScreen = c.defaultCustomScreen();
    const tickers = () => Array.from(
        c.filterCustomRows(['1111', '2222', '7765'].map((ticker, i) => ({ ticker, value: 100 - i })), c.state),
        row => row.ticker);
    const revenue = async months => {
        c.state.customScreen = { ...c.state.customScreen, revenueHigh: { enabled: true, months } };
        c.ensureCustomRevenue();
        await new Promise(resolve => setTimeout(resolve, 0));
        return tickers();
    };
    return { c, requests, technicalRequests, tickers, revenue };
}

test('預設不打勾、3 個月，不篩任何標的', () => {
    const h = harness();
    assert.equal(h.c.state.customScreen.revenueHigh.enabled, false);
    assert.equal(h.c.state.customScreen.revenueHigh.months, 3);
    assert.deepEqual(h.tickers(), ['1111', '2222', '7765']);
    assert.equal(h.requests.length, 0);
});

test('連續創高要每個月都比前一個月高：7765 十月衰退就不算連續 3 個月', async () => {
    const h = harness();
    assert.deepEqual(await h.revenue(1), ['1111', '2222', '7765']);
    assert.deepEqual(await h.revenue(2), ['1111', '2222']);
    assert.deepEqual(await h.revenue(3), ['1111']);
    assert.deepEqual(await h.revenue(4), []);
    // 每加一個月只多查那一個月。
    assert.equal(h.requests.length, 4);
    assert.ok(h.requests.every(query => query.includes('mom=gt.0')));
});

test('營收讀取失敗時明講，不當成沒有符合的標的', async () => {
    const h = harness({ fail: true });
    assert.deepEqual(await h.revenue(3), []);
    const [message] = h.c.customScreenMessages();
    assert.equal(message.failed, true);
    assert.match(message.text, /營收資料讀取失敗/);
});

test('月份往回推會跨年', () => {
    const h = harness();
    h.c.eligibleMonthKey = () => '2026-01';
    assert.deepEqual(Array.from(h.c.customScreenMonthKeys(3)), ['2026-01-01', '2025-12-01', '2025-11-01']);
});

test('自訂頁的 K 線圖跟著技術指標條件開 KD／MACD，其他頁籤與指數圖沿用原本預設', () => {
    const { c } = harness();
    const linked = () => JSON.parse(JSON.stringify(c.customKLineIndicators()));
    c.expandedTicker = '7765';
    assert.equal(linked(), null, '沒勾任何指標＝沿用原本預設');

    c.state.customScreen = { ...c.state.customScreen, period: 'week', kd: { ...c.state.customScreen.kd, enabled: true } };
    assert.deepEqual(linked(), { period: 'week', kd: true, macd: false });
    c.state.customScreen = { ...c.state.customScreen, macd: { ...c.state.customScreen.macd, enabled: true } };
    assert.deepEqual(linked(), { period: 'week', kd: true, macd: true });

    for (const view of ['daily', 'intraday', 'etf', 'assets']) {
        c.state.view = view;
        assert.equal(linked(), null, view);
    }

    c.state.view = 'custom';
    c.expandedTicker = null;
    assert.equal(linked(), null, '指數 K 線');
});

const FIELDS = ['kdK', 'kdD', 'kdCrossAge', 'macdDif', 'macdSignal', 'macdHistogram', 'macdCrossAge'];
const flush = () => new Promise(resolve => setTimeout(resolve, 0));

test('KD／MACD 讀 C# 匯出的每日檔：交叉看距離幾根，沒有資料的標的不算符合', async () => {
    const h = harness();
    h.c.state.date = '2026-12-11';
    h.c.technical = {
        fields: FIELDS,
        day: {
            1111: [60, 50, 2, -1, -1.5, 0.5, 0],   // KD 兩根前黃金交叉；MACD 這一根黃金交叉，零軸下
            2222: [60, 50, 3, 1, 1.5, -0.5, 1]     // KD 三根前黃金交叉；MACD 前一根死亡交叉
        }
    };
    const screen = h.c.defaultCustomScreen();
    const apply = changes => { h.c.state.customScreen = { ...screen, ...changes }; return h.tickers(); };

    h.c.state.customScreen = { ...screen, kd: { ...screen.kd, enabled: true } };
    h.c.ensureCustomTechnical();
    await flush();
    assert.deepEqual(h.technicalRequests, [['data/technical/2026-12-11.json.gz?v=1', h.c.decodeStaticJson]]);

    const kd = { ...screen.kd, enabled: true };
    const macd = { ...screen.macd, enabled: true };
    assert.deepEqual(apply({ kd: { ...kd, within: 3 } }), ['1111']);
    assert.deepEqual(apply({ kd: { ...kd, within: 4 } }), ['1111', '2222']);
    assert.deepEqual(apply({ kd: { ...kd, condition: 'above' } }), ['1111', '2222']);
    assert.deepEqual(apply({ kd: { ...kd, condition: 'none', min: 61 } }), []);
    assert.deepEqual(apply({ macd: { ...macd, within: 1 } }), ['1111']);
    assert.deepEqual(apply({ macd: { ...macd, condition: 'death', within: 2 } }), ['2222']);
    assert.deepEqual(apply({ macd: { ...macd, condition: 'none', zero: 'below' } }), ['1111']);
});

test('盤中遇到新的一週，週 K 改用剛走完的那一根；同一週與盤後仍用前一根', async () => {
    const h = harness();
    const { c } = h;
    c.technical = {
        fields: FIELDS, day: {},
        week: { 1111: [60, 50, 0, 1, 1, 1, 0] },
        closed: { week: { 2222: [60, 50, 0, 1, 1, 1, 0] }, month: {} }
    };
    c.state.date = '2026-12-11';
    c.state.customScreen = { ...c.state.customScreen, period: 'week', kd: { ...c.state.customScreen.kd, enabled: true } };
    c.ensureCustomTechnical();
    await flush();
    assert.deepEqual(h.tickers(), ['1111'], '盤後');

    c.state.customSource = 'intraday';
    c.intradaySummary = { trade_date: '2026-12-11' };
    assert.deepEqual(h.tickers(), ['1111'], '盤中同一週');
    c.intradaySummary = { trade_date: '2026-12-14' };
    assert.deepEqual(h.tickers(), ['2222'], '盤中新的一週');
});
