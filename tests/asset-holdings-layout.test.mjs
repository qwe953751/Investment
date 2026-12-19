import assert from 'node:assert/strict';
import fs from 'node:fs';
import test from 'node:test';

const assets = new URL('../src/Invest.Web/Infrastructure/StaticSite/Assets/', import.meta.url);
const script = fs.readFileSync(new URL('site.js', assets), 'utf8').replaceAll('\r\n', '\n');
const styles = fs.readFileSync(new URL('site.css', assets), 'utf8').replaceAll('\r\n', '\n');

test('持倉表只在自己的卡片內捲動，不會溢出壓到截圖上傳區', () => {
    const start = script.indexOf('function makeAssetHoldings(view)');
    const body = script.slice(start, script.indexOf('\nfunction ', start + 1));

    assert.match(body, /tableScroll\.className = 'asset-holdings-table-scroll'/);
    assert.match(body, /tableScroll\.append\(table\)/);
    assert.match(body, /section\.append\(tableScroll, makeAssetHoldingEditor\(view\)\)/);
    assert.match(styles, /\n\.asset-holdings-table-scroll \{\n    overflow-x: auto;/);
});

test('窄於 1100px 時，一般狀態與校對狀態都改成單欄', () => {
    const start = styles.indexOf('@media (max-width: 1100px)');
    const narrow = styles.slice(start, styles.indexOf('\n}\n', start));

    // :has() 的權重較高；窄版漏列它，校對時就會退回兩欄。
    assert.match(narrow, /\.asset-account-lower,\n    \.asset-account-lower:has\(\.asset-screenshot-review\) \{\n        grid-template-columns: minmax\(0, 1fr\);/);
});
