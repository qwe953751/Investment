import assert from 'node:assert/strict';
import fs from 'node:fs';
import test from 'node:test';
import vm from 'node:vm';

const source = fs.readFileSync(new URL('../src/Invest.Web/Infrastructure/StaticSite/Assets/stock-review.js', import.meta.url), 'utf8');
const testSource = source.replace('return { mount, sync };', 'return { productionReport, holdingDetailRows, compareHoldingDetails };');
const review = overrides => vm.runInNewContext(testSource, {
    URLSearchParams, location: { hostname: 'review.test', search: '' }, canAccessPrivateNotes: () => true, ...overrides
});

const earlier = [
    { ticker: 'OUT', name: '移出標的', quantity: 8, cost: 100 },
    { ticker: 'UP', quantity: 2, cost: 50 },
    { ticker: 'DOWN', quantity: 3, cost: 110 },
    { ticker: 'OLD', quantity: null }
];
const holdings = [
    { ticker: 'UP', quantity: 5, cost: 900 },
    { ticker: 'DOWN', quantity: 2, cost: 20 },
    { ticker: 'NEW', quantity: 1, cost: 0 },
    { ticker: 'OLD', quantity: 4 }
];

test('區間前的比較快照只用於明細，移出股數與成本取自該份快照', async () => {
    const { productionReport, holdingDetailRows } = review({
        fetchAuthenticatedAllRows: async (table, select, filter) => {
            assert.equal(table, 'asset_stock_review');
            const query = new URLSearchParams(filter);
            assert.equal(query.get('account_id'), 'eq.account-a');
            if (select === 'holdings') {
                assert.equal(query.get('snapshot_date'), 'eq.2026-11-06');
                assert.equal(query.get('captured_at'), 'not.is.null');
                return [{ holdings: earlier }];
            }
            if (query.has('limit')) return [];
            return [{ snapshot_date: '2026-11-10', captured_at: '2026-11-10T10:00:00Z', holdings,
                comparison: { previousDate: '2026-11-06', added: ['NEW'], removed: ['OUT'], adjusted: ['UP', 'DOWN'] } }];
        }
    });
    const report = await productionReport({ accountId: 'account-a', market: '台股', range: 7, through: '2026-11-16' });
    assert.equal(report.from, '2026-11-10');
    assert.equal(report.days.length, 1);
    assert.equal(report.baseline.date, '2026-11-06');
    const rows = holdingDetailRows(report.days[0], report.baseline.holdings);
    const [added, removed] = rows;
    assert.deepEqual([added.ticker, added.kind, added.before, added.after], ['NEW', 'added', 0, 1]);
    assert.deepEqual([removed.name, removed.kind, removed.before, removed.after, removed.cost], ['移出標的', 'removed', 8, 0, 100]);
});

test('成本含零值，股數變動依正負差排序，缺值固定排在最後', () => {
    const { holdingDetailRows, compareHoldingDetails } = review();
    const rows = holdingDetailRows({ day: { holdings }, added: ['NEW'], removed: ['OUT'], adjusted: ['UP', 'DOWN'] }, earlier);
    const sorted = (key, descending) =>
        Array.from([...rows].sort((a, b) => compareHoldingDetails(a, b, key, descending)), row => row.ticker);
    assert.deepEqual(sorted('cost', false), ['NEW', 'DOWN', 'OUT', 'UP', 'OLD']);
    assert.deepEqual(sorted('cost', true), ['UP', 'OUT', 'DOWN', 'NEW', 'OLD']);
    assert.deepEqual(sorted('change', false), ['OUT', 'DOWN', 'NEW', 'UP', 'OLD']);
    assert.deepEqual(sorted('change', true), ['UP', 'NEW', 'DOWN', 'OUT', 'OLD']);
});

test('OCR 寫入的復盤持股立即可見，並標示異動等下次排程重算', async () => {
    const current = [{ ticker: '2330', name: '台積電', quantity: 2, cost: 100 }];
    const { productionReport } = review({
        fetchAuthenticatedAllRows: async (table, select) => {
            assert.equal(table, 'asset_stock_review');
            if (select === 'snapshot_date,reason') return [{ snapshot_date: '2026-12-23', reason: '' }];
            assert.match(select, /ocr_applied/);
            return [{
                snapshot_date: '2026-12-23', captured_at: '2026-12-23T05:00:00Z',
                holdings: current, reason: '', note: null, comparison: null, summaries: null, ocr_applied: true
            }];
        }
    });
    const report = await productionReport({
        accountId: 'account-a', market: '台股', range: 7, through: '2026-12-23'
    });
    assert.equal(report.days[0].day.holdings[0].ticker, '2330');
    assert.equal(report.days[0].day.holdings[0].quantity, 2);
    assert.equal(report.days[0].comparisonPending, true);
    assert.match(source, /持倉已更新，異動待下次排程重算/);
});
