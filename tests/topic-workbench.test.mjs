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
    const starts = [
        siteScript.indexOf(`function ${name}(`),
        siteScript.indexOf(`async function ${name}(`)
    ].filter(index => index >= 0);
    assert.ok(starts.length > 0, `找不到 ${name}。`);
    const start = Math.min(...starts);
    const signatureEnd = siteScript.indexOf(') {', start);
    assert.ok(signatureEnd >= 0);
    const openingBrace = signatureEnd + 2;
    let depth = 0;

    for (let index = openingBrace; index < siteScript.length; index += 1) {
        if (siteScript[index] === '{') depth += 1;
        else if (siteScript[index] === '}' && --depth === 0) return siteScript.slice(start, index + 1);
    }

    throw new Error(`${name} 缺少結尾大括號。`);
}

function buildWorkbenchNodes({ topics, edits }) {
    const context = {
        topicEditableNodes: () => topics,
        topicEdits: edits,
        isTopicEditApplied: edit => edit.applied === true
    };
    vm.createContext(context);
    vm.runInContext([
        functionSource('topicWorkbenchNameKey'),
        functionSource('topicWorkbenchNodes'),
        'result = topicWorkbenchNodes();'
    ].join('\n'), context);
    return JSON.parse(JSON.stringify(context.result));
}

test('工作台把待套用的新大類、子族群與直接成員變更投影在同一棵樹', () => {
    const nodes = buildWorkbenchNodes({
        topics: [{
            id: 'official-root', name: '雲端運算', source: 'tree', parentIds: [],
            paths: [['雲端運算']], aliases: ['雲端'], directTickers: ['3017']
        }],
        // 模擬 topic_edits 的 created_at.desc,id.desc 查詢結果。
        edits: [
            { id: '7', action: '退出', node: '高速傳輸', tickers: ['2330'], enabled: true },
            { id: '6', action: '加入', node: '高速傳輸', tickers: ['2330', '2317'], enabled: true },
            { id: '5', action: '新增', node: '高速傳輸', parent: '伺服器產業', aliases: [], enabled: true },
            { id: '4', action: '新增', node: '伺服器產業', parent: '', aliases: [], enabled: true },
            { id: '3', action: '新增', node: '雲端', parent: '', aliases: [], enabled: true },
            { id: '2', action: '新增', node: '雲端 運算', parent: '', aliases: [], enabled: true },
            { id: '1', action: '新增', node: '孤兒節點', parent: '不存在的大類', aliases: [], enabled: true },
            { id: '0', action: '新增', node: '停用的大類', parent: '', aliases: [], enabled: false },
            { id: 'applied', action: '新增', node: '已套用的大類', parent: '', aliases: [], enabled: true, applied: true }
        ]
    });

    assert.equal(nodes.length, 3);
    assert.deepEqual(nodes.map(node => node.name), ['雲端運算', '伺服器產業', '高速傳輸']);
    assert.deepEqual(nodes[1], {
        id: 'pending-4', name: '伺服器產業', source: 'tree', parentIds: [],
        paths: [['伺服器產業']], aliases: [], directTickers: [], pending: true
    });
    assert.deepEqual(nodes[2].parentIds, ['pending-4']);
    assert.deepEqual(nodes[2].paths, [['伺服器產業', '高速傳輸']]);
    assert.deepEqual(nodes[2].directTickers, ['2317']);
    assert.deepEqual(nodes[0].directTickers, ['3017']);
});

test('人工編輯頁用正式分類資料，新增大類與子族群沿用 topic_edits 並等資料載入後才可編輯', () => {
    const renderer = functionSource('renderTopicEdits');
    const workbench = functionSource('makeTopicWorkbench');
    const dialog = functionSource('makeTopicWorkbenchDialog');

    assert.match(renderer, /topicWorkbenchNodes\(\)/);
    assert.match(renderer, /makeTopicWorkbench\(nodes\)/);
    assert.match(renderer, /makeTopicMemberEditor\(nodes\)/);
    assert.match(workbench, /topicEditsLoaded && topicEditsError === ''/);
    assert.match(workbench, /新增頂層大類/);
    assert.match(workbench, /新增子族群/);
    assert.match(dialog, /新增: topic \? '新增子族群' : '新增頂層大類'/);
    assert.doesNotMatch(siteScript, /TOPIC_EDITOR_PROTOTYPE|TOPIC_EDITOR_PROTOTYPE_STOCKS/);
});