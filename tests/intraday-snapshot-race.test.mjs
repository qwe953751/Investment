import assert from 'node:assert/strict';
import fs from 'node:fs';
import path from 'node:path';
import test from 'node:test';
import vm from 'node:vm';

const repositoryRoot = path.resolve(import.meta.dirname, '..');
const siteScript = fs.readFileSync(
    path.join(repositoryRoot, 'src', 'Invest.Web', 'Infrastructure', 'StaticSite', 'Assets', 'site.js'),
    'utf8');

function functionSource(name) {
    const start = siteScript.indexOf(`function ${name}(`);
    assert.ok(start >= 0, `找不到 ${name}。`);

    const openingBrace = siteScript.indexOf('{', start);
    let depth = 0;

    for (let index = openingBrace; index < siteScript.length; index += 1) {
        if (siteScript[index] === '{') {
            depth += 1;
        } else if (siteScript[index] === '}') {
            depth -= 1;

            if (depth === 0) {
                return siteScript.slice(start, index + 1);
            }
        }
    }

    throw new Error(`${name} 缺少結尾大括號。`);
}

function applySnapshot() {
    const context = {
        intradayRawSourceHash: null, intradayRanking: null, intradayRaw: null, intradayRawRevision: 0, intradayActualRunId: null,
        intradaySummary: null,
        intradaySnapshotRunId: null,
        intradaySnapshotTopicHeat: null,
        intradayRawLoadedAt: 0,
        lastIntradayLoadedAt: 0,
        // 操作記憶的盤中標記由 applyIntradaySnapshot() 一併維護，見 settings-memory.test.mjs。
        settingsMarkers: { dailyDate: null, intradayDate: null },
        publishIntradaySnapshotToSiblingTabs() {}
    };

    vm.createContext(context);
    vm.runInContext([
        "const missing = value => value === null || value === undefined || value === '';",
        functionSource('normalizeSuspensionKind'),
        functionSource('normalizeIntradaySuspended'),
        functionSource('normalizeIntradayRanking'),
        functionSource('applyIntradaySnapshot')
    ].join('\n\n'), context);

    return { context, apply: context.applyIntradaySnapshot };
}

function snapshot(runId, capturedAt, turnover) {
    return {
        runId,
        rows: [{ ticker: '2330', turnover }],
        summary: { trade_date: '2026-09-07', captured_at: capturedAt },
        topicHeat: null
    };
}

test('較舊盤中快照較晚完成時不得覆蓋較新的列表', () => {
    const { context, apply } = applySnapshot();

    // 代表自動更新先拿到 run 3，之後較早開始但較慢完成的 run 2 才回來。
    apply(snapshot(1, '2026-09-07T01:00:00Z', 100));
    apply(snapshot(3, '2026-09-07T01:04:00Z', 300));
    apply(snapshot(2, '2026-09-07T01:02:00Z', 200));

    assert.equal(context.intradaySnapshotRunId, 3);
    assert.equal(context.intradaySummary.captured_at, '2026-09-07T01:04:00Z');
    assert.equal(context.intradayRaw[0].turnover, 300);
});

test('已知 CDN 版本後，較舊的資料庫 fallback 也不得覆蓋目前快照', () => {
    const { context, apply } = applySnapshot();

    apply(snapshot(3, '2026-09-07T01:04:00Z', 300));
    apply(snapshot(null, '2026-09-07T01:02:00Z', 200));

    assert.equal(context.intradaySnapshotRunId, 3);
    assert.equal(context.intradaySummary.captured_at, '2026-09-07T01:04:00Z');
    assert.equal(context.intradayRaw[0].turnover, 300);
});

test('DB fallback保留拒倒退水位但實際run為null；revision只在接受時增加', () => {
    const { context, apply } = applySnapshot();
    apply(snapshot(3, '2026-09-07T01:04:00Z', 300));
    assert.equal(context.intradayActualRunId, 3);
    apply(snapshot(null, '2026-09-07T01:06:00Z', 400));
    assert.equal(context.intradayActualRunId, null);
    assert.equal(context.intradaySnapshotRunId, 3);
    assert.equal(context.intradayRawRevision, 2);
    apply(snapshot(2, '2026-09-07T01:02:00Z', 200));
    assert.equal(context.intradayRawRevision, 2);
    assert.equal(context.intradayRaw[0].turnover, 400);
});

function loadStaleText() {
    const context = {
        SESSION_START_MINUTE: 9 * 60,
        INTRADAY_STALE_AFTER: '09:15',
        INTRADAY_STALE_MINUTES: 10,
        TAIPEI_CLOCK: new Intl.DateTimeFormat('en-GB', {
            timeZone: 'Asia/Taipei', hour: '2-digit', minute: '2-digit', hour12: false
        }),
        TAIPEI_DATE: new Intl.DateTimeFormat('en-CA', {
            timeZone: 'Asia/Taipei', year: 'numeric', month: '2-digit', day: '2-digit'
        }),
        schedule: { intradayStart: '08:40', emergingIntradayEnd: '15:05' },
        toTaipeiText: value => value
    };
    vm.runInNewContext([
        functionSource('parseHourMinute'),
        functionSource('isTaiwanIntradaySession'),
        functionSource('intradayStaleText')
    ].join('\n'), context);
    return context.intradayStaleText;
}

test('開盤後停在今天的盤前快照時顯示中斷提醒', () => {
    const staleText = loadStaleText();
    const capture = '2026-12-16T08:57:59+08:00';
    assert.equal(staleText('2026-12-16', capture, new Date('2026-12-16T09:10:00+08:00')), '');
    assert.match(staleText('2026-12-16', capture, new Date('2026-12-16T11:04:00+08:00')), /盤前報價/);
});

test('當日盤中快照逾時才顯示提醒，復原和正常收盤後不提示', () => {
    const staleText = loadStaleText();
    const capture = '2026-12-16T11:00:00+08:00';
    assert.match(staleText('2026-12-16', capture, new Date('2026-12-16T11:11:00+08:00')), /更新延遲/);
    assert.equal(staleText('2026-12-16', capture, new Date('2026-12-16T11:02:00+08:00')), '');
    assert.equal(staleText('2026-12-16', '2026-12-16T15:04:00+08:00', new Date('2026-12-16T15:20:00+08:00')), '');
    assert.equal(staleText('2026-12-18', '2026-12-18T13:34:00+08:00', new Date('2026-12-19T11:04:00+08:00')), '');
});

test('盤中榜單採用當日開盤後有成交的快照，盤前或昨日資料改用盤後備援', () => {
    const context = {
        SESSION_START_MINUTE: 9 * 60,
        TAIPEI_CLOCK: new Intl.DateTimeFormat('en-GB', {
            timeZone: 'Asia/Taipei', hour: '2-digit', minute: '2-digit', hour12: false
        }),
        TAIPEI_DATE: new Intl.DateTimeFormat('en-CA', { timeZone: 'Asia/Taipei' }),
        isRankedIntradayRawRow: row => row.kind !== 'etf'
    };
    vm.runInNewContext([
        functionSource('parseHourMinute'),
        functionSource('hasUsableIntradayRanking')
    ].join('\n'), context);

    const now = new Date('2026-12-16T11:04:00+08:00');
    const today = { trade_date: '2026-12-16', captured_at: '2026-12-16T09:01:00+08:00' };
    const rows = [{ symbol: '2330', turnover: 500 }];
    assert.equal(context.hasUsableIntradayRanking(rows, today, now), true);
    assert.equal(context.hasUsableIntradayRanking(rows, { ...today, captured_at: '2026-12-16T08:57:00+08:00' }, now), false);
    assert.equal(context.hasUsableIntradayRanking(rows, { ...today, trade_date: '2026-12-15' }, now), false);
    assert.equal(context.hasUsableIntradayRanking([{ symbol: '0050', kind: 'etf', turnover: 500 }], today, now), false);
    assert.equal(context.hasUsableIntradayRanking([{ symbol: '2330', turnover: 0 }], today, now), false);
    assert.equal(context.hasUsableIntradayRanking(null, today, now), false);
});

test('設定 CDN 的盤中排行遇到 CDN 失敗時保留快照並按原週期重試，零全市場 REST 請求', async () => {
    let cdnRequests = 0;
    let restRequests = 0;
    const context = {
        intradayCdn: {}, supabase: {}, intradayCdnDegraded: false,
        intradayRaw: null, intradaySummary: null,
        intradayRefreshMs: 120_000, intradayRawLoadedAt: 0, lastIntradayLoadedAt: 0,
        console: { warn() {}, info() {} },
        fetchIntradayCdnSnapshot: async () => { cdnRequests += 1; throw new Error('CDN offline'); },
        fetchIntradayRows: async () => { restRequests += 1; return []; },
        fetchIntradaySummary: async () => ({})
    };
    vm.runInNewContext([
        functionSource('intradayIsStale'),
        'async ' + functionSource('ensureIntradaySnapshotResult')
    ].join('\n'), context);
    assert.equal(await context.ensureIntradaySnapshotResult(true, false, false), false);
    assert.equal(await context.ensureIntradaySnapshotResult(true, false, false), false);
    assert.equal(cdnRequests, 1);

    context.intradayRaw = [{ symbol: '2330', turnover: 500 }];
    context.intradaySummary = { trade_date: '2026-12-16' };
    assert.equal(await context.ensureIntradaySnapshotResult(true, true, false), true);
    assert.equal(cdnRequests, 2);
    assert.equal(restRequests, 0);
});

test('盤中無有效快照會保持盤中頁籤並載入最近一個完整盤後交易日', async () => {
    const calls = [];
    const context = {
        dates: ['2026-12-14', '2026-12-15'], intradayRawRevision: 3, intradayRaw: null, intradaySummary: null,
        state: { view: 'intraday' },
        ensureIntradaySnapshot: async () => false,
        rankingJobIsCurrent: () => true,
        hasUsableIntradayRanking: () => false,
        loadCloseRanking: async (job, fallbackDate) => { calls.push([job.selection.view, fallbackDate]); }
    };
    vm.runInNewContext('async ' + functionSource('loadIntradayResult'), context);
    await context.loadIntradayResult({ selection: context.state }, false);
    assert.deepEqual(calls, [['intraday', '2026-12-15']]);
    assert.equal(context.state.view, 'intraday');
});
