import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { test } from 'node:test';
import vm from 'node:vm';

const script = readFileSync(new URL('../src/Invest.Web/Infrastructure/StaticSite/Assets/site.js', import.meta.url), 'utf8');
const selection = script.slice(script.indexOf('const topicComparisonCache'), script.indexOf('async function loadIntradayTopicHeat'));

test('盤後直接讀取所選權重的伺服器分數，0% 顯示原有前期變化，盤中保留原快照', () => {
    const period = {
        periodDays: 1,
        rows: [{
            topicId: 'chip', rankChange: -3,
            comparisons: [
                { weight: 0, newsWeight: 0, score: 67, rank: 8, marketRankChange: 0 },
                { weight: 0.05, newsWeight: 0.05, score: 68, rank: 6, marketRankChange: 2 },
                { weight: 0.10, newsWeight: 0.10, score: 69, rank: 4, marketRankChange: 4 }
            ]
        }]
    };
    const state = { topicPeriod: 1, topicNewsWeight: null };
    const intraday = { isIntraday: true, rows: [] };
    const context = vm.createContext({
        state, topicData: { defaultNewsWeight: 0.05, periods: [period] },
        INTRADAY_TOPIC_PERIOD: 'intraday', intradayTopicPeriod: intraday
    });
    vm.runInContext(selection, context);
    assert.equal(context.topicPeriod().rows[0].rankChange, 2);
    state.topicNewsWeight = 0;
    assert.equal(context.topicPeriod().rows[0].compositeScore, 67);
    assert.equal(context.topicPeriod().rows[0].rankChange, -3);
    state.topicNewsWeight = 0.10;
    assert.equal(context.topicPeriod().rows[0].compositeScore, 69);
    state.topicPeriod = 'intraday';
    assert.equal(context.topicPeriod(), intraday);
    state.topicPeriod = 1;
    delete period.rows[0].comparisons;
    assert.equal(context.topicPeriod(), period);
});
