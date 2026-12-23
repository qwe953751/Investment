import assert from 'node:assert/strict';
import fs from 'node:fs';
import path from 'node:path';
import test from 'node:test';
import vm from 'node:vm';

const root = path.resolve(import.meta.dirname, '..');
const siteScript = fs.readFileSync(
    path.join(root, 'src', 'Invest.Web', 'Infrastructure', 'StaticSite', 'Assets', 'site.js'), 'utf8');
const siteCss = fs.readFileSync(
    path.join(root, 'src', 'Invest.Web', 'Infrastructure', 'StaticSite', 'Assets', 'site.css'), 'utf8');
const migration = fs.readFileSync(path.join(root, 'db', '080_asset_ocr_effective_holdings.sql'), 'utf8');

function functionSource(name) {
    const start = siteScript.indexOf(`function ${name}(`);
    assert.ok(start >= 0, `找不到 ${name}。`);
    const openingBrace = siteScript.indexOf('{', start);
    let depth = 0;
    for (let index = openingBrace; index < siteScript.length; index += 1) {
        if (siteScript[index] === '{') depth += 1;
        if (siteScript[index] === '}') {
            depth -= 1;
            if (depth === 0) return siteScript.slice(start, index + 1);
        }
    }
    throw new Error(`${name} 缺少結尾大括號。`);
}

function applyMode() {
    const context = {};
    vm.createContext(context);
    vm.runInContext(functionSource('assetOcrApplyMode'), context);
    return context.assetOcrApplyMode;
}

function helpBubble(market) {
    const document = {
        createElement(tagName) {
            return {
                tagName,
                children: [],
                attributes: {},
                append(...children) { this.children.push(...children); },
                setAttribute(name, value) { this.attributes[name] = value; }
            };
        }
    };
    const context = { document, ASSET_OCR_MAX_FILES: 20 };
    vm.createContext(context);
    vm.runInContext(functionSource('makeAssetOcrHelp'), context);
    return context.makeAssetOcrHelp({ market });
}

test('非當天日期沒有勾選差異時仍可用目前持股覆蓋復盤快照', () => {
    assert.equal(applyMode()('2026-12-22', '2026-12-23', 0, false), 'overwrite-review-snapshots');
});

test('有勾選差異時仍套用持股；今天只允許無差異快照', () => {
    const mode = applyMode();
    assert.equal(mode('2026-12-22', '2026-12-23', 2, false), 'apply');
    assert.equal(mode('2026-12-23', '2026-12-23', 0, true), 'save-current-snapshot');
    assert.equal(mode('2026-12-23', '2026-12-23', 0, false), 'blocked');
});

test('零差異覆蓋仍走同一個交易，寫入指定日至今天的選股復盤快照', () => {
    assert.match(siteScript, /p_changes:\s*selected\.length === 0 \? \[\] : assetOcrHoldingChanges/);
    assert.match(migration, /insert into public\.asset_stock_review[\s\S]*?generate_series\(0, today - p_effective_date\)/);
    assert.match(migration, /comparison = null, summaries = null/);
});

test('OCR 長說明放在可點開的泡泡，簡短說明留在上傳區', () => {
    const help = helpBubble('台股');
    assert.equal(help.tagName, 'details');
    assert.equal(help.className, 'asset-ocr-help');
    assert.equal(help.children[0].tagName, 'summary');
    const bubble = help.children[1];
    const text = bubble.children.map(child => child.textContent).join(' ');
    assert.match(text, /Supabase 私有空間/);
    assert.match(text, /以目前持股覆蓋這段復盤快照/);
    assert.match(siteScript, /上傳持股截圖，核對辨識差異後更新持股與選股復盤/);
    assert.match(siteCss, /\.asset-ocr-help-bubble/);
});

test('財神只能更新自己的帳戶，Frank 的既有政策不變', () => {
    const sql = fs.readFileSync(path.join(root, 'db', '081_fortune_ocr_and_agent_login_alert.sql'), 'utf8');
    assert.match(sql, /when 'fortune@investment\.local' then exists \([\s\S]*?a\.id = p_account_id and o\.name = '財神'\)/);
    assert.match(sql, /else false/);
    assert.doesNotMatch(sql, /drop policy|to anon/);
    // 081 換掉的是 080 裡的這一段；080 若改寫，081 會中止而不是默默沒生效。
    const guard = sql.match(/\$guard\$([\s\S]*?)\$guard\$/)[1];
    assert.ok(migration.includes(guard));
});

test('只有 Frank 的登入會叫選股復盤重算', () => {
    const call = siteScript.indexOf('void requestAssetStockReview(view.id)');
    assert.match(siteScript.slice(call - 200, call), /loginAccount\?\.email === FRANK_ADMIN_EMAIL/);
});
