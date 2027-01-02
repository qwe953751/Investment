import assert from 'node:assert/strict';
import { execFileSync } from 'node:child_process';
import fs from 'node:fs';
import path from 'node:path';
import test from 'node:test';
import vm from 'node:vm';

const root = path.resolve(import.meta.dirname, '..');
const assets = path.join(root, 'src', 'Invest.Web', 'Infrastructure', 'StaticSite', 'Assets');
const siteScript = fs.readFileSync(path.join(assets, 'site.js'), 'utf8');
const performanceScript = fs.readFileSync(path.join(assets, 'asset-performance-ui.js'), 'utf8');
const css = fs.readFileSync(path.join(assets, 'site.css'), 'utf8').replaceAll('\r\n', '\n');
const dotnet = process.platform === 'win32'
    ? path.join(process.env.LOCALAPPDATA, 'Microsoft', 'dotnet', 'dotnet.exe') : 'dotnet';
const formulas = execFileSync(dotnet,
    [path.join(root, 'src/Invest.Web/bin/Release/net10.0/Invest.Web.dll'), 'asset-formulas'],
    { encoding: 'utf8', windowsHide: true });

function functionSource(name) {
    const start = siteScript.indexOf(`function ${name}(`);
    assert.ok(start >= 0, `找不到 ${name}。`);
    let depth = 0;

    for (let index = siteScript.indexOf('{', start); index < siteScript.length; index += 1) {
        if (siteScript[index] === '{') {
            depth += 1;
        } else if (siteScript[index] === '}' && --depth === 0) {
            return siteScript.slice(start, index + 1);
        }
    }

    throw new Error(`${name} 缺少結尾大括號。`);
}

const manual = (accountId, snapshotYear, totalAssets) =>
    ({ id: `${accountId}-${snapshotYear}`, ownerId: '', accountId, snapshotYear, totalAssets, cost: 0, updatedAt: '' });
const snapshot = (accountId, snapshotDate, totalValue) => ({ accountId, snapshotDate, totalValue });
const flow = (flowDate, amountTwd) => ({ flowDate, direction: 'deposit', currency: 'TWD', amount: amountTwd, amountTwd });
const account = (id, name, twdTotalValue, cashFlows = []) =>
    ({ id, name, ownerId: 'o', market: '台股', annualScope: 'account', twdTotalValue, totalValue: twdTotalValue, cashFlows });

// 正式頁面的順序：site.js 的函式先宣告，再由 C# 公式模組與 asset-performance-ui.js 接手。
function page(today, state = {}, usToday = today) {
    const context = {
        TAIPEI_DATE: { format: () => today }, NEW_YORK_DATE: { format: () => usToday },
        assetAnnualSnapshotRows: [], assetAccountValueSnapshotRows: [], assetAccountValueSnapshotsAvailable: true,
        assetAccountCreatedDates: new Map(), assetArchivedAccounts: [],
        assetValueSnapshotRows: [], assetValueSnapshotsAvailable: true, assetPerformanceValuationRows: [],
        assetCashFlowAvailable: true, assetCashFlowAdjusted: true, assetLatestUsdTwdRate: null,
        assetYearEndUsdTwdRates: null, assetTrendMode: 'profit', assetTrendPeriodByKey: new Map(),
        ASSET_DEFAULT_TREND_PERIOD: '3M', assetTrendRowsForPeriod: rows => rows, assetCurrency: String,
        assetAccountView: view => view, renderAssetsDashboard() {}, assetTrendTooltipText() {},
        makeAssetValueTrendCard: (rows, options) => ({ rows, options, querySelector: () => null, append() {} }),
        makeAssetAnnualPreviewMetric() {}, makeAssetAnnualPreviewSection() {},
        makeAssetAnnualPreviewMonthChart() {}, makeAssetCashFlowSection() {},
        ...state
    };
    vm.createContext(context);
    vm.runInContext([
        ...['assetMarketToday', 'assetNumber', 'assetSum', 'assetSumComplete', 'assetCashFlowNet', 'assetNativeToTwd', 'assetTwdToNative',
            'assetYearEndUsdTwdRate', 'assetAnnualPreviewFundingCostNativeFor', 'assetAnnualPreviewFundingCostFor',
            'assetAnnualPreviewRowsFor', 'assetAnnualPreviewOwnerView', 'assetSnapshotNearMonthEnd', 'assetAnnualPreviewMonthRowsFor',
            'assetAnnualPreviewRoundedPercent', 'assetAnnualPreviewTrendClass', 'assetAnnualPreviewPercentText'
        ].map(functionSource),
        formulas,
        performanceScript
    ].join('\n\n'), context);
    return context;
}

const summary = rows => JSON.parse(JSON.stringify(rows.map(row =>
    [row.year, row.status, row.totalAssets, row.assetPerformanceResult.gain])));

const accounts = () => [account('a', '台股存股', 1500, [flow('2026-03-01', 100)]), account('b', '美股', 2599)];
const yearEndState = () => ({
    assetAnnualSnapshotRows: [manual('a', 2025, 1000), manual('b', 2025, 2000)],
    assetAccountValueSnapshotRows: [
        snapshot('a', '2026-11-30', 1400), snapshot('b', '2026-11-30', 2500),
        snapshot('a', '2026-12-31', 1500.4), snapshot('b', '2026-12-31', 2600)
    ]
});

test('跨年後去年自動採用 12/31 每日快照，今年以它當期初', () => {
    const state = yearEndState();
    const before = page('2026-12-31', state);
    assert.deepEqual(summary(before.assetAnnualPreviewRowsFor(before.assetAnnualPreviewOwnerView({ id: 'o' }, accounts()))), [
        [2026, '目前年度', 4099, 999],
        [2025, '歷史快照', 3000, null]
    ]);

    const after = page('2027-01-01', state);
    const rows = after.assetAnnualPreviewRowsFor(after.assetAnnualPreviewOwnerView({ id: 'o' }, accounts()));
    assert.deepEqual(summary(rows), [
        [2027, '目前年度', 4099, -1],
        [2026, '年底快照', 4100, 1000],
        [2025, '歷史快照', 3000, null]
    ]);
    assert.equal(rows[1].cost, 100);
    assert.equal(rows[1].id, '');

    const single = after.assetAnnualPreviewRowsFor(accounts()[1]);
    assert.deepEqual(summary(single), [
        [2027, '目前年度', 2599, -1],
        [2026, '年底快照', 2600, 600],
        [2025, '歷史快照', 2000, null]
    ]);
});

test('跨年後當年損益圖以去年 12/31 快照為基準', () => {
    const views = accounts();
    const context = page('2027-01-02', { ...yearEndState(), assetAccountsOf: () => views });
    const card = context.makeAssetValueTrendCard(
        [{ date: '2026-12-31', value: 4100 }, { date: '2027-01-01', value: 4099 }, { date: '2027-01-02', value: 4150 }],
        { periodKey: 'owner:o', available: true });

    assert.deepEqual(JSON.parse(JSON.stringify(card.rows.map(row => [row.date, row.value]))),
        [['2027-01-01', -1], ['2027-01-02', 50]]);
});

test('報酬率＝投資損益 ÷ 期初總資產，與出入金日期無關，年度、今年與月份相同', () => {
    for (const date of ['2026-01-02', '2026-07-01', '2026-12-31']) {
        const views = [account('a', '台股存股', 1500, [flow(date, 100)]), account('b', '美股', 2860)];
        const context = page('2027-01-02', yearEndState());
        const percents = view => context.assetAnnualPreviewRowsFor(view)
            .map(row => context.assetAnnualPreviewPercentText(row.assetPerformanceResult.percent));

        assert.deepEqual([...percents(views[0])], ['0.0%', '+40.0%', '—']);
        assert.deepEqual([...percents(views[1])], ['+10.0%', '+30.0%', '—']);
        assert.deepEqual([...percents(context.assetAnnualPreviewOwnerView({ id: 'o' }, views))], ['+6.3%', '+33.3%', '—']);
        assert.equal(context.assetAnnualPreviewMonthRowsFor(views[1], 2026).months.at(-1).mom, 4);
    }

    assert.doesNotMatch(performanceScript, /Dietz|估算）|估算，/);
});

const usAccount = value => ({ ...account('b', '美股', value), market: '美股' });

test('美股 12/31 收盤算在去年：新年第一天美股今年損益為 0', () => {
    const state = yearEndState();
    state.assetAccountValueSnapshotRows = [snapshot('a', '2026-12-31', 1500), snapshot('b', '2026-12-30', 2700), snapshot('b', '2026-12-31', 2600)];
    const views = [accounts()[0], usAccount(2600)];
    const context = page('2027-01-01', state);

    assert.deepEqual(summary(context.assetAnnualPreviewRowsFor(views[1])).slice(0, 2),
        [[2027, '目前年度', 2600, 0], [2026, '年底快照', 2600, 600]]);
    assert.deepEqual(summary(context.assetAnnualPreviewRowsFor(context.assetAnnualPreviewOwnerView({ id: 'o' }, views)))[0],
        [2027, '目前年度', 4100, 0]);
});

test('台北已跨年、美國還沒：美股頁仍是去年，總覽的美股部分今年損益為 0', () => {
    const state = yearEndState();
    state.assetAccountValueSnapshotRows = [snapshot('a', '2026-12-31', 1500), snapshot('b', '2026-12-30', 2700)];
    const views = [accounts()[0], usAccount(2650)];
    const context = page('2027-01-01', state, '2026-12-31');

    assert.deepEqual(summary(context.assetAnnualPreviewRowsFor(views[1]))[0], [2026, '目前年度', 2650, 650]);
    const rows = context.assetAnnualPreviewRowsFor(context.assetAnnualPreviewOwnerView({ id: 'o' }, views));
    assert.deepEqual(summary(rows)[0], [2027, '目前年度', 4150, 0]);

    // 美國也跨年後，12/31 快照還沒進來就照實說資料不齊，不拿 12/30 或目前金額代替。
    const later = page('2027-01-02', state, '2027-01-01');
    assert.equal(later.assetPerformanceYearEnd(views, 2026).value, null);
});

test('12/31 是週末時，美股年底取最後一個平日，台股仍取 12/31', () => {
    const context = page('2029-01-02', { assetAccountValueSnapshotRows: [
        snapshot('a', '2028-12-31', 100), snapshot('b', '2028-12-28', 1), snapshot('b', '2028-12-29', 200)] });
    assert.equal(context.assetPerformanceYearEnd([accounts()[0], usAccount(0)], 2028).value, 300);
});

test('帳戶表年度只計同期金流，現金與損益各自保留缺值', () => {
    const state = yearEndState();
    state.assetAccountValueSnapshotRows.find(row => row.accountId === 'a' && row.snapshotDate === '2026-12-31').cash = 150;
    const view = {
        ...account('a', '台股存股', 1700, [flow('2024-12-31', 500), flow('2026-03-01', 100),
            flow('2027-01-01', 50), flow('2027-02-01', 200)]),
        cash: 40, twdCash: 40
    };
    const context = page('2027-01-02', state);
    const periods = context.assetAccountTablePeriods({ id: 'o' }, [view]);
    const amounts = year => context.assetAccountTableAnnualAmounts(context.assetAccountTableAnnualRows(periods, year)[0], year);

    assert.deepEqual([...context.assetAccountTableYears(periods)], [2027, 2026, 2025, 2024]);
    assert.deepEqual([amounts(2027).cashTwd, amounts(2027).funding.twdNet, Math.round(amounts(2027).gain)], [40, 50, 150]);
    assert.deepEqual([amounts(2026).cashTwd, amounts(2026).funding.twdNet, Math.round(amounts(2026).gain)], [150, 100, 400]);
    assert.deepEqual([amounts(2025).cashTwd, amounts(2025).funding.twdNet, amounts(2025).gain], [null, 0, null]);
    context.assetCashFlowAdjusted = false;
    assert.equal(Math.round(amounts(2026).gain), 400);
});

test('帳戶表保留美股原幣金流，缺固定匯率時台幣金流與損益留空', () => {
    const view = { ...usAccount(2700), cashFlows: [{ ...flow('2026-12-30', null), amount: 10, currency: 'USD' }] };
    const state = yearEndState();
    state.assetAccountValueSnapshotRows.find(row => row.accountId === 'b' && row.snapshotDate === '2026-12-31').cash = 315;
    const context = page('2027-01-02', state);
    const historicalPeriod = context.assetAccountTablePeriods({ id: 'o' }, [view]);
    const history = context.assetAccountTableAnnualAmounts(context.assetAccountTableAnnualRows(historicalPeriod, 2026)[0], 2026);

    assert.deepEqual([history.cashTwd, history.cashNative], [315, null]);
    assert.deepEqual([history.funding.nativeNet, history.funding.twdNet, history.gain], [10, null, null]);
    const beforeUsNewYear = page('2027-01-01', state, '2026-12-31');
    const periods = beforeUsNewYear.assetAccountTablePeriods({ id: 'o' }, [view]);
    assert.equal(beforeUsNewYear.assetAccountTableAnnualAmounts(beforeUsNewYear.assetAccountTableAnnualRows(periods, 2027)[0], 2027).gain, 0);
});

test('帳戶表沿用年度期末名單，資料日期取最新市場快照而非更新時間', () => {
    const stable = account('a', '存股', 2000);
    const added = account('b', '美股', 3000);
    const old = account('c', '舊帳戶', 200);
    const removed = { ...account('d', '舊台股帳戶', 400, [flow('2025-03-01', 100), flow('2026-10-13', 30)]),
        createdAt: '2025-01-01T00:00:00Z', deletedAt: '2026-10-30T00:00:00Z',
        snapshots: [{ ...snapshot('d', '2025-12-31', 200), cash: 40 }, snapshot('d', '2026-09-30', 400)],
        annualSnapshots: [manual('d', 2025, 200)], valuations: [] };
    const context = page('2027-01-02', {
        TAIPEI_DATE: new Intl.DateTimeFormat('en-CA', { timeZone: 'Asia/Taipei' }),
        assetAccountCreatedDates: new Map([['a', '2025-04-01T00:00:00Z'], ['b', '2026-06-01T00:00:00Z']]),
        assetArchivedAccounts: [removed, { ...removed, id: 'foreign', ownerId: 'another' }],
        assetAccountValueSnapshotRows: [{ ...snapshot('a', '2026-12-30', 1000), updatedAt: '2027-01-02T03:00:00Z' },
            { ...snapshot('a', '2026-12-29', 900), updatedAt: '2027-01-02T09:00:00Z' }, snapshot('c', '2026-06-10', 200)]
    });
    context.assetMarketToday = () => '2027-01-02';
    const periods = context.assetAccountTablePeriods({ id: 'o' }, [stable, added, old]);
    const rowsFor = year => context.assetAccountTableAnnualRows(periods, year);
    const accountsAndDates = year => Array.from(rowsFor(year), row => [row.view.id, row.latestSnapshot?.snapshotDate]);

    assert.deepEqual(accountsAndDates(2027), [['a', undefined], ['b', undefined], ['c', undefined]]);
    assert.deepEqual(accountsAndDates(2026), [['a', '2026-12-30'], ['b', undefined], ['c', '2026-06-10']]);
    assert.deepEqual(accountsAndDates(2025), [['a', undefined], ['d', '2025-12-31']]);
    const archive = context.assetAccountTableAnnualAmounts(rowsFor(2025).at(-1), 2025);
    assert.deepEqual([archive.cashTwd, archive.funding.twdNet, archive.gain], [40, 100, 100]);
});

test('今年尚無日快照時延續目前持倉，歷史年度及已有同年快照的帳戶維持快照口徑', () => {
    const views = [account('a', '台股', 1700, [flow('2025-03-01', 500)]), usAccount(2700)];
    const context = page('2027-01-01', yearEndState(), '2026-12-31');
    const periods = () => context.assetAccountTablePeriods({ id: 'o' }, views);
    const rows = year => Array.from(context.assetAccountTableAnnualRows(periods(), year), row =>
        [row.view.id, row.useCurrentHoldings, row.latestSnapshot?.snapshotDate]);

    assert.deepEqual(rows(2027), [['a', true, undefined], ['b', true, undefined]]);
    assert.deepEqual(rows(2026), [['a', false, '2026-12-31'], ['b', false, '2026-12-31']]);
    assert.deepEqual(rows(2025), [['a', false, undefined], ['b', false, undefined]]);

    context.assetAccountValueSnapshotRows.push(snapshot('a', '2027-01-01', 1600), snapshot('b', '2027-01-01', 2600));
    assert.deepEqual(rows(2027), [['a', false, '2027-01-01'], ['b', true, undefined]]);
});

test('缺月底快照的月份顯示缺值，不拿月中的數字當月底；長週末仍算月底', () => {
    const context = page('2027-01-01', { assetAccountValueSnapshotRows: [
        snapshot('b', '2026-08-28', 800), snapshot('b', '2026-09-30', 1000), snapshot('b', '2026-10-26', 1300),
        snapshot('b', '2026-11-30', 1100), snapshot('b', '2026-12-31', 1210)] });
    const months = context.assetAnnualPreviewMonthRowsFor(usAccount(1210), 2026).months;

    assert.deepEqual([...months.slice(7)].map(row => [row.month, row.value, row.mom]),
        [[8, 800, null], [9, 1000, 25], [10, null, null], [11, 1100, null], [12, 1210, 10]]);
});

test('手動年度資料優先於每日快照', () => {
    const state = yearEndState();
    state.assetAnnualSnapshotRows.push(manual('a', 2026, 1700));
    const context = page('2027-01-01', state);
    const rows = context.assetAnnualPreviewRowsFor(context.assetAnnualPreviewOwnerView({ id: 'o' }, accounts()));

    assert.equal(rows[1].totalAssets, 4300);
    assert.equal(rows[1].missingNote, undefined);
    assert.equal(context.assetAnnualPreviewRowsFor(accounts()[0])[1].id, 'a-2026');
});

test('有帳戶缺年底資料時列出帳戶名稱，不顯示部分合計', () => {
    const state = yearEndState();
    state.assetAccountValueSnapshotRows = state.assetAccountValueSnapshotRows
        .filter(row => row.accountId !== 'b' || row.snapshotDate !== '2026-12-31');
    const context = page('2027-01-01', state);
    const rows = context.assetAnnualPreviewRowsFor(context.assetAnnualPreviewOwnerView({ id: 'o' }, accounts()));

    assert.deepEqual(summary(rows).slice(0, 2), [[2027, '目前年度', 4099, null], [2026, '資料不齊', null, null]]);
    assert.equal(rows[1].missingNote, '缺少「美股」的 2026 年底總資產，不顯示部分合計。');
    assert.equal(context.assetAnnualPreviewRowsFor(accounts()[1])[1].missingNote,
        '缺少 2026/12/31 的資產快照，可用「新增年度」補上。');
});

test('今年才新增的帳戶在去年底以 0 計，不讓總覽整列變成缺值', () => {
    const context = page('2027-03-01', {
        ...yearEndState(),
        assetAccountValueSnapshotRows: [...yearEndState().assetAccountValueSnapshotRows, snapshot('c', '2027-02-01', 500)]
    });
    const views = [...accounts(), account('c', '新帳戶', 510, [flow('2027-02-01', 500)])];
    const rows = context.assetAnnualPreviewRowsFor(context.assetAnnualPreviewOwnerView({ id: 'o' }, views));

    assert.deepEqual(summary(rows), [
        [2027, '目前年度', 4609, 9],
        [2026, '年底快照', 4100, 1000],
        [2025, '歷史快照', 3000, null]
    ]);

    // 剛建立、還沒有任何快照與出入金的帳戶也一樣。
    const empty = [...accounts(), account('d', '今天新增', 0)];
    assert.equal(context.assetPerformanceYearEnd(empty, 2026).value, 4100);
    assert.equal(context.assetPerformanceYearEnd(empty, 2025).value, 3000);
});

test('2026/12/31 以前的快照由瀏覽器逐帳戶寫入，不能拿來推定帳戶不存在', () => {
    const context = page('2027-01-01', {
        assetAnnualSnapshotRows: [manual('a', 2025, 1000)],
        assetAccountValueSnapshotRows: [snapshot('a', '2026-09-02', 1100), snapshot('b', '2026-09-29', 2100)]
    });
    const yearEnd = context.assetPerformanceYearEnd(accounts(), 2025);

    assert.equal(yearEnd.value, null);
    assert.deepEqual(JSON.parse(JSON.stringify(yearEnd.missing.map(view => view.name))), ['美股']);
});

test('每日快照讀不到時，去年仍保留一列並說明原因', () => {
    const context = page('2027-01-01', {
        ...yearEndState(), assetAccountValueSnapshotRows: [], assetAccountValueSnapshotsAvailable: false
    });
    const rows = context.assetAnnualPreviewRowsFor(context.assetAnnualPreviewOwnerView({ id: 'o' }, accounts()));

    assert.deepEqual(summary(rows).map(row => row.slice(0, 3)),
        [[2027, '目前年度', 4099], [2026, '資料不齊', null], [2025, '歷史快照', 3000]]);
    assert.match(rows[1].missingNote, /每日快照暫時無法讀取/);
});

test('沒有快照但有完整 12/31 日末淨值時採用日末淨值；全新帳戶不多出空白年度', () => {
    const valuations = [['a', 1500], ['b', 2600]].map(([account_id, net_value_twd]) =>
        ({ account_id, valuation_date: '2026-12-31', net_value_twd }));
    const context = page('2027-01-01', { assetPerformanceValuationRows: valuations });
    const rows = context.assetAnnualPreviewRowsFor(context.assetAnnualPreviewOwnerView({ id: 'o' }, accounts()));
    assert.deepEqual(summary(rows)[1].slice(0, 3), [2026, '日末淨值', 4100]);

    const fresh = page('2027-03-01', { assetAccountValueSnapshotRows: [snapshot('c', '2027-02-01', 500)] });
    assert.deepEqual(summary(fresh.assetAnnualPreviewRowsFor(account('c', '新帳戶', 510))).map(row => row[0]), [2027]);
});

test('四捨五入後是 0 的百分比顯示持平，不留負號與漲跌色', () => {
    const context = page('2027-01-01');

    for (const value of [-0.0244, 0, 0.04]) {
        assert.equal(context.assetAnnualPreviewPercentText(value), '0.0%');
        assert.equal(context.assetAnnualPreviewTrendClass(value), 'unchanged');
    }

    assert.equal(context.assetAnnualPreviewPercentText(-0.06), '-0.1%');
    assert.equal(context.assetAnnualPreviewTrendClass(-0.06), 'negative');
    assert.equal(context.assetAnnualPreviewPercentText(12.34), '+12.3%');
    assert.equal(context.assetAnnualPreviewPercentText(null), '—');
    assert.equal(context.assetAnnualPreviewTrendClass(null), '');
    assert.match(functionSource('makeAssetAnnualPreviewMonthChart'), /assetAnnualPreviewTrendClass\(mom\) \|\| 'empty'/);
});

test('月圖寬度依月數調整，只有一個月時長條不會撐滿或被裁切', () => {
    const rules = [...css.matchAll(/\.asset-annual-preview-month-items \{([^}]*)\}/g)].map(match => match[1]);

    assert.equal(rules.length, 2);
    rules.forEach(rule => assert.doesNotMatch(rule, /min-width/));
    assert.match(css, /\.asset-annual-preview-month-bar \{[^}]*width: min\(44%, 36px\);/);
});

test('美股歷史年度用該年底以前最近一筆匯率，缺匯率不拿目前匯率代替', () => {
    const context = page('2027-01-05', {
        assetLatestUsdTwdRate: { date: '2027-01-04', rate: 40 },
        assetYearEndUsdTwdRates: [
            { date: '2024-12-20', rate: 29 }, { date: '2025-12-30', rate: 30 },
            { date: '2025-12-31', rate: 31 }, { date: '2026-12-30', rate: 33 }
        ]
    });

    assert.equal(context.assetYearEndUsdTwdRate(2025).rate, 31);
    assert.equal(context.assetYearEndUsdTwdRate(2026).rate, 33);
    assert.equal(context.assetYearEndUsdTwdRate(2024), null);
    assert.equal(context.assetNativeToTwd(100, '美股', context.assetYearEndUsdTwdRate(2025)), 3100);
    assert.equal(context.assetTwdToNative(3100, '美股', context.assetYearEndUsdTwdRate(2025)), 100);
    assert.equal(context.assetNativeToTwd(100, '美股', context.assetYearEndUsdTwdRate(2024)), null);
    assert.equal(context.assetNativeToTwd(100, '美股'), 4000);
});

test('自動帶入的年度可以新增手動值取代，已有手動值才算重複', () => {
    const addForm = functionSource('makeAssetAnnualPreviewAddForm');
    const editValue = functionSource('makeAssetAnnualPreviewTotalValue');

    assert.match(addForm, /const exists = rows\.some\(row => row\.year === year && row\.id !== ''\);/);
    assert.match(addForm, /assetNativeToTwd\(totalAssetsNative, view\.market, assetYearEndUsdTwdRate\(year\)\)/);
    assert.match(addForm, /缺少 \$\{year\} 年底的官方美元匯率，暫時無法新增這一年。/);
    assert.match(editValue, /缺少 \$\{row\.year\} 年底官方匯率，暫時無法編輯/);
});

test('年度出入金與投資損益帶正負號，總資產不帶，零與缺值不加符號', () => {
    const context = {};
    vm.createContext(context);
    vm.runInContext(['assetNumber', 'assetCurrency', 'assetAnnualPreviewSignedText'].map(functionSource).join('\n'), context);

    assert.deepEqual([-535000, 1270539, 0, -0.4, 0.4, null].map(context.assetAnnualPreviewSignedText),
        ['-NT$535,000', '+NT$1,270,539', 'NT$0', 'NT$0', 'NT$0', '—']);
    assert.match(functionSource('makeAssetAnnualPreviewTotalValue'), /assetCurrency\(/);
    assert.doesNotMatch(functionSource('makeAssetAnnualPreviewTotalValue'), /SignedText/);
});

test('投資損益正紅負綠零灰，出入金維持中性色', () => {
    const section = functionSource('makeAssetAnnualPreviewSection');

    assert.match(section, /makeAssetAnnualPreviewValue\('年度出入金', row\.cost\),/);
    assert.match(section, /asset-annual-preview-net \$\{netAsset === null \? '' : assetAnnualPreviewTrendClass\(Math\.round\(netAsset\)\)\}/);
    for (const [tone, color] of [['positive', '--up-text'], ['negative', '--down-text'], ['unchanged', '--text-muted']]) {
        assert.ok(css.includes(`.asset-annual-preview-net.${tone} > strong {\n    color: var(${color});`));
    }
});
