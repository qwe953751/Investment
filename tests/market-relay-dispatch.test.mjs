import assert from 'node:assert/strict';
import { spawnSync } from 'node:child_process';
import { chmod, mkdtemp, readFile, rm, symlink, mkdir, writeFile } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import test from 'node:test';
import { fileURLToPath } from 'node:url';
import { decide, sinceMs } from '../scripts/market-run-gate.mjs';
import { jobBlock, stepBlock, stepRun } from './helpers/workflow-steps.mjs';
import { readWorkflow } from './helpers/invest-workflows.mjs';

// 2026-12 美股、日韓漏收的原因是 GitHub schedule 晚 3～23 小時。改由盤中接力鏈準時派工，
// 這裡真的執行 workflow 裡的 shell，驗證什麼時候派、派誰、會不會重複。

const root = fileURLToPath(new URL('..', import.meta.url));
const skip = process.platform === 'win32' ? '這些 shell 是 bash，只在 macOS／Linux 驗證' : false;
const intraday = await readWorkflow('intraday.yml');
const wait = stepRun(stepBlock(jobBlock(intraday, 'hop'), '等到開盤'));
const functions = wait.slice(wait.indexOf('maybe_kick_market() {'), wait.indexOf('\n# 配息排程只看台北日曆'));

// ── 去重判斷 ─────────────────────────────────────────────────────────────

const since = sinceMs('2026-12-22', '07:30');
const run = (created, status, conclusion = null, event = 'workflow_dispatch') =>
    ({ id: 1, event, status, conclusion, created_at: created });

for (const [label, runs, expected] of [
    ['今天還沒有執行', [], true],
    ['昨天的成功不算今天的', [run('2026-12-21T02:30:00Z', 'completed', 'success')], true],
    ['昨天的 cron 在今天清晨才送到，不算今天的', [run('2026-12-21T20:00:00Z', 'completed', 'success', 'schedule')], true],
    ['正在排隊', [run('2026-12-21T23:31:00Z', 'queued')], false],
    ['正在執行', [run('2026-12-21T23:31:00Z', 'in_progress')], false],
    ['等待併發鎖', [run('2026-12-21T23:31:00Z', 'pending')], false],
    ['準時的 cron 已成功', [run('2026-12-21T23:30:00Z', 'completed', 'success', 'schedule')], false],
    ['第一次失敗再試一次', [run('2026-12-21T23:31:00Z', 'completed', 'failure')], true],
    ['失敗兩次就停', [run('2026-12-21T23:31:00Z', 'completed', 'failure'), run('2026-12-22T00:00:00Z', 'completed', 'cancelled')], false]
]) {
    test(`去重：${label} → ${expected ? '派工' : '不派'}`, () => assert.equal(decide(runs, since).dispatch, expected));
}

test('參數不對就報錯，不會默默不派工', () => {
    assert.throws(() => sinceMs('2026/12/22', '07:30'));
    assert.throws(() => sinceMs('2026-12-22', '730'));
    assert.throws(() => decide(null, since));
});

// ── 接力鏈裡的派工時段 ─────────────────────────────────────────────────

async function kick({ now, runs = [], ghFails = false, times = 1 }) {
    const directory = await mkdtemp(join(tmpdir(), 'market-kick-'));
    try {
        const bin = join(directory, 'bin');
        await mkdir(bin);
        await symlink(join(root, 'scripts'), join(directory, 'scripts'));
        const calls = join(directory, 'calls.log');
        const fake = async (name, text) => {
            await writeFile(join(bin, name), text);
            await chmod(join(bin, name), 0o755);
        };
        await fake('gh', `#!/usr/bin/env bash
if [[ "$*" == *"--method POST"* ]]; then echo "$*" >> "${calls}"; exit 0; fi
${ghFails ? 'exit 1' : `cat <<'JSON'\n${JSON.stringify(runs)}\nJSON`}
`);
        await fake('date', `#!/usr/bin/env node
const t = new Date(${Date.parse(`${now}:00+08:00`)} + 8 * 3600e3);
const iso = t.toISOString();
const out = { '+%u': String(t.getUTCDay() || 7), '+%H%M': iso.slice(11, 13) + iso.slice(14, 16), '+%F': iso.slice(0, 10),
    '+%s': String(${Date.parse(`${now}:00+08:00`)} / 1000), '+%F %T': iso.slice(0, 19).replace('T', ' ') }[process.argv[2]];
if (!out) process.exit(1);
console.log(out);
`);
        const result = spawnSync('bash', ['--noprofile', '--norc', '-c',
            `set +e\nset -uo pipefail\n${functions}\n${'maybe_kick_markets\n'.repeat(times)}echo finished`], {
            cwd: directory, encoding: 'utf8', timeout: 30_000,
            env: { ...process.env, LC_ALL: 'en_US.UTF-8', PATH: `${bin}:${process.env.PATH}`, RUNNER_TEMP: directory, GITHUB_REPOSITORY: 'example/repo' }
        });
        assert.match(result.stdout, /finished/, result.stderr);
        const posted = (await readFile(calls, 'utf8').catch(() => '')).split('\n').filter(Boolean).map(line =>
            line.match(/[a-z-]+\.yml/)[0] + (line.match(/inputs\[market\]=(\w+)/)?.[1].replace(/^/, ':') ?? ''));
        return { result, posted };
    } finally {
        await rm(directory, { recursive: true, force: true });
    }
}

const US = 'us-daily-snapshot.yml';
const ASIA_LIVE = 'asia-market-overview-intraday.yml';
const ASIA_DAILY = 'asia-market-overview-daily.yml';
const REVIEW_TW = 'asset-stock-review.yml:tw';
const REVIEW_US = 'asset-stock-review.yml:us';

for (const [label, now, expected] of [
    ['週二 07:29 還太早', '2026-12-22T07:29', []],
    ['週二 07:30 派美股與日韓盤中', '2026-12-22T07:30', [US, ASIA_LIVE, REVIEW_US]],
    ['週一早上沒有美股收盤', '2026-12-21T07:30', [ASIA_LIVE]],
    ['週六早上只有美股', '2026-12-26T07:35', [US, REVIEW_US]],
    ['週日什麼都不派', '2026-12-27T07:35', []],
    ['接力鏈晚醒到 15:10，補派美股', '2026-12-22T15:10', [US, REVIEW_US]],
    ['週二 17:30 派日韓盤後', '2026-12-22T17:30', [US, ASIA_DAILY, REVIEW_US]],
    ['週二 18:20 派台股復盤', '2026-12-22T18:20', [US, ASIA_DAILY, REVIEW_TW, REVIEW_US]],
    ['週二 22:00 仍可補派日韓盤後', '2026-12-22T22:00', [ASIA_DAILY, REVIEW_TW]],
    ['週三 02:00 不派', '2026-12-23T02:00', []]
]) {
    test(`派工時段：${label}`, { skip }, async () => assert.deepEqual((await kick({ now })).posted, expected));
}

test('同一棒連續檢查不會重複派工', { skip }, async () => {
    assert.deepEqual((await kick({ now: '2026-12-22T07:30', times: 3 })).posted, [US, ASIA_LIVE, REVIEW_US]);
});

test('今天已成功就不派', { skip }, async () => {
    const runs = ['tw', 'us'].map(market => ({ ...run('2026-12-22T10:21:00Z', 'completed', 'success'), display_title: `持倉復盤快照（${market}）` }));
    assert.deepEqual((await kick({ now: '2026-12-22T18:30', runs })).posted, []);
});

test('上傳截圖觸發的 pending 不算今天的復盤快照', { skip }, async () => {
    const runs = [{ ...run('2026-12-22T10:21:00Z', 'completed', 'success'), display_title: '持倉復盤快照（pending）' }];
    assert.deepEqual((await kick({ now: '2026-12-22T21:00', runs })).posted, [REVIEW_TW]);
});

test('復盤流程的標題與接力鏈比對的字串一致', async () => {
    assert.match(await readWorkflow('asset-stock-review.yml'), /run-name: 持倉復盤快照（\$\{\{ inputs\.market \|\| 'cron' \}\}）/);
});

// ── 加密貨幣與月營收 ─────────────────────────────────────────────────

async function side(now, runs = []) {
    const directory = await mkdtemp(join(tmpdir(), 'side-dispatch-'));
    try {
        const calls = join(directory, 'calls.log');
        const at = Date.parse(`${now}:00+08:00`) / 1000;
        await writeFile(join(directory, 'gh'), `#!/usr/bin/env bash
if [[ "$*" == *"--method POST"* ]]; then echo "$*" >> "${calls}"; exit 0; fi
cat <<'JSON'\n${JSON.stringify(runs)}\nJSON
`);
        await writeFile(join(directory, 'date'), `#!/usr/bin/env node
let [a, b, c] = process.argv.slice(2);
let at = ${at}, format = a;
if (a === '-d') { at = b.startsWith('@') ? Number(b.slice(1)) : Date.parse(b.replace(' ', 'T') + '+08:00') / 1000; format = c; }
const iso = new Date((at + 28800) * 1000).toISOString();
const out = { '+%s': String(at), '+%F': iso.slice(0, 10), '+%d': iso.slice(8, 10), '+%H%M': iso.slice(11, 13) + iso.slice(14, 16),
    '+%H:%M': iso.slice(11, 16), '+%F %T': iso.slice(0, 19).replace('T', ' ') }[format];
if (!out) process.exit(1);
console.log(out);
`);
        for (const name of ['gh', 'date']) await chmod(join(directory, name), 0o755);
        const result = spawnSync('bash', ['scripts/relay-side-dispatch.sh', 'once'], {
            cwd: root, encoding: 'utf8', timeout: 30_000,
            env: { ...process.env, PATH: `${directory}:${process.env.PATH}`, RUNNER_TEMP: directory, GITHUB_REPOSITORY: 'example/repo' }
        });
        assert.equal(result.status, 0, result.stderr);
        return (await readFile(calls, 'utf8').catch(() => '')).match(/[a-z-]+\.yml/g) ?? [];
    } finally {
        await rm(directory, { recursive: true, force: true });
    }
}

const CRYPTO = 'crypto-market-snapshot.yml';
for (const [label, now, runs, expected] of [
    ['跨午夜也照半小時派加密', '2026-12-24T00:10', [run('2026-12-23T15:30:00Z', 'completed', 'success')], [CRYPTO]],
    ['20 分鐘前才跑過加密就不派', '2026-12-24T00:10', [run('2026-12-23T15:50:00Z', 'completed', 'success')], []],
    ['加密還在跑就不派', '2026-12-24T00:10', [run('2026-12-23T16:05:00Z', 'in_progress')], []],
    ['公告期 09:19 還沒到月營收時刻', '2027-01-08T09:19', [], [CRYPTO]],
    ['公告期 09:20 起派月營收', '2027-01-08T09:20', [], [CRYPTO, 'revenue.yml']],
    ['公告期每個時刻各派一次', '2027-01-08T11:25', [run('2027-01-08T01:21:00Z', 'completed', 'success')], [CRYPTO, 'revenue.yml']],
    ['公告期過後白天不派月營收', '2026-12-23T18:00', [], [CRYPTO]],
    ['公告期過後 19:20 派一次', '2026-12-23T19:20', [], [CRYPTO, 'revenue.yml']]
]) {
    test(`整天派工：${label}`, { skip }, async () => assert.deepEqual(await side(now, runs), expected));
}

test('等待與收集期間都會檢查整天派工', () => {
    assert.match(wait.slice(wait.indexOf('while :; do')), /relay-side-dispatch\.sh once/);
    const hop = jobBlock(intraday, 'hop');
    assert.ok(hop.indexOf('relay-side-dispatch.sh loop') < hop.indexOf('-- intraday --loop'));
});

test('查不到狀態時給警告、不派工，也不讓接力鏈中斷', { skip }, async () => {
    const { result, posted } = await kick({ now: '2026-12-22T07:30', ghFails: true });
    assert.deepEqual(posted, []);
    assert.match(result.stdout, /::warning::查不到美股盤後快照的執行狀態/);
});

test('開始收集或交棒之前都會先檢查派工', () => {
    const first = wait.indexOf('\nmaybe_kick_markets\n');
    assert.ok(first > 0 && first < wait.indexOf('if in_session; then'));
    const loop = wait.slice(wait.indexOf('while :; do'));
    assert.ok(loop.indexOf('maybe_kick_markets') > 0 && loop.indexOf('maybe_kick_markets') < loop.indexOf('exit 0'));
});

// ── 晚到的排程不能把盤中數字當收盤 ───────────────────────────────────────

async function gate(workflow, step, hhmm, day, skipWait = '') {
    const directory = await mkdtemp(join(tmpdir(), 'market-gate-'));
    try {
        await writeFile(join(directory, 'date'), `#!/usr/bin/env bash\n[ "$1" = "+%u" ] && echo ${day} || echo ${hhmm}\n`);
        await chmod(join(directory, 'date'), 0o755);
        const output = join(directory, 'out');
        const result = spawnSync('bash', ['--noprofile', '--norc', '-e', '-c', stepRun(stepBlock(jobBlock(await readWorkflow(workflow), 'gate'), step))],
            { encoding: 'utf8', env: { ...process.env, PATH: `${directory}:${process.env.PATH}`, GITHUB_OUTPUT: output, SKIP_WAIT: skipWait } });
        assert.equal(result.status, 0, result.stderr);
        return (await readFile(output, 'utf8')).trim() === 'run=true';
    } finally {
        await rm(directory, { recursive: true, force: true });
    }
}

test('美股：台北 21:00～07:00 不執行，其他時間執行', { skip }, async () => {
    for (const [time, expected] of [['0659', false], ['0700', true], ['0730', true], ['1030', true], ['0900', true], ['2059', true], ['2100', false], ['0152', false]]) {
        assert.equal(await gate(US, '確認現在不是美股交易時段', time, 3), expected, time);
    }
    assert.equal(await gate(US, '確認現在不是美股交易時段', '2300', 3, 'true'), true);
});

test('日韓：平日 08:00～17:30 不執行，其他時間與週末執行', { skip }, async () => {
    for (const [time, day, expected] of [['0759', 3, true], ['0800', 3, false], ['0930', 3, false], ['1729', 3, false], ['1730', 3, true], ['2300', 3, true], ['1000', 6, true]]) {
        assert.equal(await gate(ASIA_DAILY, '確認現在不是日韓交易時段', time, day), expected, `${day} ${time}`);
    }
});

test('主要工作都受時段檢查控制，排行漏收有獨立警報', async () => {
    for (const [name, job, label] of [[US, 'snapshot', '美股成交排行'], [ASIA_DAILY, 'backfill', '日韓成交排行']]) {
        const workflow = await readWorkflow(name);
        const block = jobBlock(workflow, job);
        assert.match(block, /needs: gate/);
        assert.match(block, /if: \$\{\{ needs\.gate\.outputs\.run == 'true' \}\}/);
        assert.ok(block.indexOf('-- verify-turnover') > block.indexOf('-- market-turnover'));
        assert.match(block, new RegExp(`alert-clear "${label}"`));
        assert.match(block, new RegExp(`alert "${label}" warning`));
    }
});
