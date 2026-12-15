import assert from 'node:assert/strict';
import fs from 'node:fs';
import vm from 'node:vm';
import test from 'node:test';

const source = fs.readFileSync(new URL('../src/Invest.Web/Features/Assets/Preview/stock-review-records.js', import.meta.url), 'utf8');
const records = vm.runInNewContext(source + '\nStockReviewRecords');
const copy = value => JSON.parse(JSON.stringify(value));

test('正式持倉擷取股數並保留來源尚未提供股數的標的', () => {
    const actual = records.holdings([
        { ticker: ' aapl ', name: 'Apple', quantity: 2, cost: 715.20 },
        { ticker: '0050', quantity: null },
        { ticker: '6464', quantity: 0 },
        { ticker: '*', quantity: 8 }
    ]);
    assert.deepEqual(copy(actual),
        [{ ticker: 'AAPL', name: 'Apple', quantity: 2, cost: 715.20 }, { ticker: '0050', name: '0050', quantity: null, cost: null }]);
});

test('移轉舊版本日期與名單時保留理由與未知股數', () => {
    const actual = records.legacy(JSON.stringify({ reason: '技術', rows: [{ ticker: '2330', name: '台積電' }],
        days: [{ date: '2026-12-14', reason: '營收', tickers: ['2330', '0050'] }] }));
    assert.deepEqual(copy(actual), { legacyReason: '技術', legacy: [{ date: '2026-12-14', capturedAt: null, reason: '營收',
        holdings: [{ ticker: '2330', name: '台積電', quantity: null, cost: null }, { ticker: '0050', name: '0050', quantity: null, cost: null }] }] });
});

test('較早的逐檔紀錄可沿用最近一次理由', () => {
    const actual = records.legacy(JSON.stringify([{ ticker: '2330', reason: '' }, { ticker: '2330', reason: ' 營收 ' }]));
    assert.deepEqual(copy(actual), { legacyReason: '營收', legacy: [] });
});
