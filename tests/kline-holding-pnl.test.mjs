import assert from 'node:assert/strict';
import fs from 'node:fs';
import test from 'node:test';
import vm from 'node:vm';

const assetsDirectory = new URL('../src/Invest.Web/Infrastructure/StaticSite/Assets/', import.meta.url);
const siteScript = fs.readFileSync(new URL('site.js', assetsDirectory), 'utf8');
const siteStyles = fs.readFileSync(new URL('site.css', assetsDirectory), 'utf8');

function functionSource(name) {
    const start = siteScript.indexOf(`function ${name}(`);
    assert.ok(start >= 0, `找不到 ${name} 函式。`);

    const openingBrace = siteScript.indexOf('{', siteScript.indexOf(')', start));
    let depth = 0;

    for (let index = openingBrace; index < siteScript.length; index += 1) {
        if (siteScript[index] === '{') depth += 1;
        if (siteScript[index] === '}') {
            depth -= 1;
            if (depth === 0) return siteScript.slice(start, index + 1);
        }
    }

    throw new Error(`${name} 函式沒有結尾大括號。`);
}

class PreviewElement {
    children = [];

    set textContent(value) {
        this.text = String(value);
        this.children = [];
    }

    get textContent() {
        return this.text + this.children.map(child => typeof child === 'string' ? child : child.textContent).join('');
    }

    append(...items) {
        this.children.push(...items);
    }
}

function createKLineHoldingContext() {
    const accounts = [
        { id: 'tw-one', ownerId: 'frank', market: '台股' },
        { id: 'tw-two', ownerId: 'frank', market: '台股' },
        { id: 'us-one', ownerId: 'frank', market: '美股' }
    ];
    const holdings = [
        { accountId: 'tw-one', ticker: '6690', quantity: 100, cost: 29000 },
        { accountId: 'tw-two', ticker: '6690', quantity: 100, cost: 30360 },
        { accountId: 'us-one', ticker: '6690', quantity: 100, cost: 10000 },
        { accountId: 'tw-one', ticker: '6690', quantity: -1, cost: 500 },
        { accountId: 'tw-one', ticker: '6690', quantity: 1, cost: -500 }
    ];
    const context = vm.createContext({
        SITE_ACCESS: 'admin',
        klineReferenceLines: { cost: true },
        ASSET_HOLDINGS_VIEW_ENABLED: false,
        assetOwners: [{ id: 'frank', name: 'Frank' }],
        assetAccountRows: accounts,
        assetHoldingRows: holdings,
        assetSelectedOwnerId: '',
        loginAccount: { defaultAssetOwnerName: 'Frank' },
        assetTickerQuotes: new Map([
            ['6690', { close: 315.5 }],
            ['FREE', { close: 315.5 }]
        ]),
        assetLatestUsQuotes: new Map([['AAPL', { close: 220 }]]),
        document: { createElement: () => new PreviewElement() },
        KLINE_PRICE_SCALE_AVERAGES: [],
        KLINE_MOVING_AVERAGES: [],
        missing: value => value === null || value === undefined,
        niceKLineScale: () => ({ min: 1, max: 500 })
    });

    vm.runInContext([
        functionSource('assetNumber'),
        functionSource('assetActiveOwner'),
        functionSource('assetAccountsOf'),
        functionSource('assetHoldingsOf'),
        functionSource('assetHoldingTicker'),
        functionSource('assetHoldingForAccount'),
        functionSource('klineMarketKey'),
        functionSource('klineHoldingCost'),
        functionSource('klineHoldingCostPriceText'),
        functionSource('assetUnrealizedPercent'),
        functionSource('assetSignClass'),
        functionSource('assetTrendPercentText'),
        functionSource('renderKLineLegend')
    ].join('\n'), context);

    return context;
}

function holdingCost(context, ticker, market) {
    return vm.runInContext(`klineHoldingCost(${JSON.stringify(ticker)}, ${JSON.stringify(market)})`, context);
}

function renderLegend(context, result) {
    context.previewHoldingCost = result;
    return vm.runInContext("renderKLineLegend([], previewHoldingCost).children.at(-1)", context);
}

test('K 線持倉損益沿用資產帳戶報價並合併同市場持倉', () => {
    const context = createKLineHoldingContext();
    const result = holdingCost(context, ' 6690 ', 'TW');

    assert.equal(result.quantity, 200);
    assert.equal(result.totalCost, 59360);
    assert.equal(result.averageCost, 296.8);
    assert.equal(result.unrealized, 3740);
    assert.equal(result.market, '台股');
    assert.equal(vm.runInContext('assetUnrealizedPercent(previewPnl.unrealized, previewPnl.totalCost)',
        Object.assign(context, { previewPnl: result })), 6.3);
});

test('零成本和缺少任何一筆持倉報價時保留均價但隱藏損益率', () => {
    const context = createKLineHoldingContext();
    const free = { accountId: 'tw-one', ticker: 'FREE', quantity: 100, cost: 0 };
    context.assetHoldingRows = [free];
    const zeroCost = holdingCost(context, 'FREE', '台股');

    assert.equal(zeroCost.averageCost, 0);
    assert.equal(vm.runInContext('assetUnrealizedPercent(holding.unrealized, holding.totalCost)',
        Object.assign(context, { holding: zeroCost })), null);
    assert.doesNotMatch(renderLegend(context, zeroCost).textContent, /%/);

    context.assetHoldingRows = [
        { accountId: 'tw-one', ticker: 'NOQUOTE', quantity: 1, cost: 20 },
        { accountId: 'tw-two', ticker: 'NOQUOTE', quantity: 1, cost: 30 }
    ];
    const missingQuote = holdingCost(context, 'NOQUOTE', '台股');

    assert.equal(missingQuote.averageCost, 25);
    assert.equal(missingQuote.unrealized, null);
    assert.doesNotMatch(renderLegend(context, missingQuote).textContent, /%/);
});

test('持倉均價旁的百分比沿用資產用語、正負號和紅漲綠跌色彩', () => {
    const context = createKLineHoldingContext();
    const profit = renderLegend(context, holdingCost(context, '6690', '台股'));
    const profitRate = profit.children.find(child => child instanceof PreviewElement);

    assert.equal(profit.textContent, '持倉成本均價 NT$296.80 (+6.3%)');
    assert.equal(profitRate.className, 'positive');

    const loss = renderLegend(context, { averageCost: 335.97, market: '台股', totalCost: 67194, unrealized: -4129 });
    const lossRate = loss.children.find(child => child instanceof PreviewElement);

    assert.equal(loss.textContent, '持倉成本均價 NT$335.97 (−6.1%)');
    assert.equal(lossRate.className, 'negative');
    assert.match(siteStyles, /\.daily-kline-legend > span::before\s*\{/);
    assert.match(siteStyles, /\.daily-kline-holding-cost-legend\s*\{[^}]*white-space:\s*nowrap;/s);
    assert.match(siteStyles, /\.positive\s*\{\s*color:\s*var\(--up-text\)/);
    assert.match(siteStyles, /\.negative\s*\{\s*color:\s*var\(--down-text\)/);
});

test('成本線關閉時不建立持倉損益顯示', () => {
    const context = createKLineHoldingContext();
    context.klineReferenceLines = { cost: false };

    assert.equal(holdingCost(context, '6690', '台股'), null);
    context.klineReferenceLines.cost = true;
    assert.equal(holdingCost(context, '6690', '台股').market, '台股');
});
