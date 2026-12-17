import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import test from 'node:test';
import vm from 'node:vm';

const script = readFileSync(new URL('../src/Invest.Web/Infrastructure/StaticSite/Assets/site.js', import.meta.url), 'utf8');
const section = (start, end) => script.slice(script.indexOf(start), script.indexOf(end, script.indexOf(start)));
const tick = () => new Promise(resolve => setImmediate(resolve));

function deferred() {
    let resolve;
    const promise = new Promise(done => { resolve = done; });
    return { promise, resolve };
}

function snapshot(run, overrides = {}) {
    return {
        run_id: run,
        trade_date: '2026-12-17',
        captured_at: '2026-12-17T05:' + String(run).padStart(2, '0') + ':00Z',
        has_sufficient_data: true,
        rows: [{ topicId: 'servers', compositeScore: 72, members: [{ ticker: '2330' }] }],
        ...overrides
    };
}

function harness(overrides = {}) {
    const displayed = [];
    const context = vm.createContext({
        state: { view: 'topics' },
        topicData: { periods: [] },
        intradayTopicPeriod: null,
        intradayTopicRunId: null,
        intradayTopicLoadError: '',
        intradayCdn: {},
        intradayRaw: null,
        intradayActualRunId: null,
        intradaySummary: null,
        supabase: null,
        lastIntradayTopicLoadedAt: 0,
        topicIntradayKLineCapturedAt: null,
        topicIntradayKLines: new Map(),
        topicIntradayKLinePromises: new Map(),
        INTRADAY_TOPIC_HEAT_VIEW: 'intraday_topic_heat_latest',
        isIntradayTopicDataView: () => true,
        fetchIntradayTopicCdnSnapshot: async () => snapshot(44),
        ensureIntradaySnapshot: async () => false,
        publishIntradayTopicToSiblingTabs() {},
        toTaipeiText: value => value,
        el: () => ({ replaceChildren() {} }),
        renderTopicTabs() {},
        renderSnapshotNote() {},
        renderTopicPanel: () => displayed.push(context.intradayTopicPeriod?.runId),
        console: { warn() {} },
        ...overrides
    });
    vm.runInContext([
        section('let topicDataLoading = null;', 'function prepareTopics('),
        section('let intradayTopicLoading = null;', 'function renderTopicTabs(')
    ].join('\n'), context);
    return {
        context,
        displayed,
        readQuote: ticker => vm.runInContext('intradayTopicMemberQuotes', context)?.get(ticker),
        setQuotes: (run, value, date = '2026-12-17') => {
            context.intradayActualRunId = run;
            context.intradayRaw = [{ symbol: '2330', monthly_change_percent: value }];
            context.intradaySummary = { trade_date: date };
            return context.updateIntradayTopicMemberQuotes();
        }
    };
}

test('先畫上一輪，族群榜驗證完成就更新，即使全市場報價還沒回應', async () => {
    const topics = deferred();
    const raw = deferred();
    let calls = 0;
    const { context, displayed } = harness({
        fetchIntradayTopicCdnSnapshot: () => { calls++; return topics.promise; },
        ensureIntradaySnapshot: () => raw.promise
    });

    assert.equal(context.applyIntradayTopicHeat(snapshot(42), false), true);
    const pending = context.loadTopics();
    const concurrent = context.loadIntradayTopicHeat();
    await tick();
    assert.deepEqual(displayed, [42]);
    assert.equal(calls, 1);

    topics.resolve(snapshot(44));
    await Promise.all([pending, concurrent]);
    assert.deepEqual(displayed, [42, 44]);
    raw.resolve(false);
});

test('冷開畫出完整族群榜，不必先拿到任何全市場報價', async () => {
    const raw = deferred();
    const { context, displayed } = harness({ ensureIntradaySnapshot: () => raw.promise });
    await context.loadTopics();
    assert.equal(displayed.at(-1), 44);
    raw.resolve(false);
});

test('拒絕不完整、時間倒退和舊輪結果，明細只補榜單的同日同輪', () => {
    const { context, readQuote, setQuotes } = harness();
    assert.equal(context.applyIntradayTopicHeat(snapshot(42), false), true);
    assert.equal(setQuotes(42, 4.2), true);

    assert.equal(context.applyIntradayTopicHeat(snapshot(44, { has_sufficient_data: false }), false), false);
    assert.equal(context.applyIntradayTopicHeat(snapshot(44, { rows: [{}] }), false), false);
    assert.equal(context.applyIntradayTopicHeat(snapshot(44, { captured_at: snapshot(41).captured_at }), false), false);
    assert.equal(context.applyIntradayTopicHeat(snapshot(41), false), false);
    assert.equal(setQuotes(44, 4.4), false);
    assert.equal(readQuote('2330').monthly_change_percent, 4.2);
    assert.equal(context.intradayTopicPeriod.runId, 42);

    assert.equal(context.applyIntradayTopicHeat(snapshot(43), false), true);
    assert.equal(readQuote('2330'), undefined);
    assert.equal(setQuotes(43, 4.3, '2026-12-16'), false);
    assert.equal(setQuotes(43, 4.3), true);
    assert.equal(readQuote('2330').monthly_change_percent, 4.3);
});

test('兩個資料庫備援共用五秒，耗盡後保留上一輪與原資料時間', async () => {
    let elapsed = 0;
    const budget = [];
    const { context } = harness({
        supabase: { url: 'https://fixture.invalid', anonKey: 'fixture' },
        performance: { now: () => elapsed },
        fetchIntradayTopicCdnSnapshot: async () => { throw new Error('CDN unavailable'); },
        fetchJsonAttempt: async (_url, _options, timeout) => {
            budget.push(timeout);
            if (budget.length === 1) {
                elapsed += 3_000;
                return [];
            }
            throw new Error('database timeout');
        }
    });

    assert.equal(context.applyIntradayTopicHeat(snapshot(42), false), true);
    await context.loadTopics();
    assert.deepEqual(budget, [5_000, 2_000]);
    assert.equal(context.intradayTopicPeriod.runId, 42);
    assert.equal(context.intradayTopicPeriod.capturedAt, snapshot(42).captured_at);
    assert.match(context.intradayTopicLoadError, /保留上一輪/);
});
