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
const syncMigration = fs.readFileSync(path.join(root, 'db', '082_asset_snapshot_sync.sql'), 'utf8');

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

test('零差異用使用者確認的日期範圍，同交易保存復盤與資產重估佇列', () => {
    assert.match(siteScript, /selected\.length === 0 \? \[\] : assetOcrHoldingChanges/);
    assert.match(syncMigration, /insert into public\.asset_stock_review[\s\S]*?generate_series\(0, p_through_date - p_effective_date\)/);
    assert.match(syncMigration, /comparison = null, summaries = null[\s\S]*?insert into public\.asset_snapshot_jobs/);
    assert.match(syncMigration, /asset_confirmed_holdings_after_effective_date/);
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

test('手動持倉與 OCR 用同一登入儲存，成功後安排復盤和資產工作', () => {
    const call = functionSource('saveAssetHoldings');
    assert.match(call, /rpc\/save_asset_holdings/);
    assert.match(call, /if \(response.ok\) \{\s*void requestAssetStockReview/);
    assert.match(functionSource('saveAssetManualHoldings'), /saveAssetHoldings.*'manual'/);
});

test('持股與出入金的日期用帳戶所屬市場的日期，前端與資料庫同一條規則', () => {
    const context = { TAIPEI_DATE: { format: () => '2027-01-01' }, NEW_YORK_DATE: { format: () => '2026-12-31' } };
    vm.runInNewContext(functionSource('assetMarketToday'), context);
    assert.equal(context.assetMarketToday('美股'), '2026-12-31');
    assert.equal(context.assetMarketToday('台股'), '2027-01-01');
    assert.equal(context.assetMarketToday(undefined), '2027-01-01');

    for (const name of ['saveAssetManualHoldings', 'makeAssetHoldingBatchEditor']) {
        assert.match(functionSource(name), /assetMarketToday\(view\.market\)/);
        assert.doesNotMatch(functionSource(name), /TAIPEI_DATE/);
    }

    const sql = fs.readFileSync(path.join(root, 'db', '086_asset_us_trading_date.sql'), 'utf8');
    assert.match(sql, /= '美股'\s+then 'America\/New_York' else 'Asia\/Taipei' end\)::date;/);
    // 除了「今天」的定義，函式內容必須與 085 相同。
    const body = file => fs.readFileSync(path.join(root, 'db', file), 'utf8').replaceAll('\r\n', '\n')
        .match(/as \$\$([\s\S]*?)\$\$;/)[1].replace(/(    --[^\n]*\n)?    today date := [\s\S]*?::date;\n/, '');
    assert.equal(body('086_asset_us_trading_date.sql'), body('085_asset_manual_holding_replacement.sql'));
});
