import assert from 'node:assert/strict';
import { spawnSync } from 'node:child_process';
import { chmod, mkdir, mkdtemp, readFile, rm, symlink, writeFile } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import test from 'node:test';
import { fileURLToPath } from 'node:url';
import { jobBlock, stepBlock, stepRun } from './helpers/workflow-steps.mjs';
import { readWorkflow } from './helpers/invest-workflows.mjs';

// 2026-12 的「保存狀態」被拒 3 次：另一個流程先推了 data，這裡的 git push 沒有重試，整輪標紅。
// 「保存行情快取」用同一種寫法，撞到就會擋住當天發布。這裡用真的 git 與本機 bare repo 重現兩個流程同時寫入。

const root = fileURLToPath(new URL('..', import.meta.url));
const skip = process.platform === 'win32' ? '這支腳本是 bash，只在 macOS／Linux 驗證' : false;
const daily = await readWorkflow('daily-snapshot.yml');
const job = jobBlock(daily, 'snapshot');

function git(cwd, ...args) {
    const run = spawnSync('git', args, { cwd, encoding: 'utf8' });
    assert.equal(run.status, 0, `git ${args.join(' ')}\n${run.stderr}`);
    return run.stdout.trim();
}

async function withTwoWriters(body) {
    const directory = await mkdtemp(join(tmpdir(), 'push-data-'));
    try {
        const origin = join(directory, 'origin.git');
        git(directory, 'init', '-q', '--bare', '-b', 'data', origin);
        await mkdir(join(directory, 'scripts'));
        await symlink(join(root, 'scripts/push-data-branch.sh'), join(directory, 'scripts/push-data-branch.sh'));
        const clone = async (name, seed) => {
            const path = join(directory, name);
            git(directory, 'clone', '-q', origin, path);
            git(path, 'config', 'user.name', name);
            git(path, 'config', 'user.email', `${name}@example.invalid`);
            if (seed) {
                git(path, 'checkout', '-q', '-b', 'data');
                await writeFile(join(path, 'STATUS.md'), 'seed\n');
                git(path, 'add', '-A');
                git(path, 'commit', '-qm', 'seed');
                git(path, 'push', '-q', 'origin', 'data');
            }
            return path;
        };
        const data = await clone('data', true);
        const other = await clone('other', false);
        await body({ directory, origin, data, other });
    } finally {
        await rm(directory, { recursive: true, force: true });
    }
}

async function commit(path, file, text, message) {
    await mkdir(join(path, file, '..'), { recursive: true });
    await writeFile(join(path, file), text);
    git(path, 'add', '-A');
    git(path, 'commit', '-qm', message);
}

const env = { ...process.env, PUSH_DATA_RETRY_SECONDS: '0' };
const push = cwd => spawnSync('bash', ['../scripts/push-data-branch.sh'], { cwd, encoding: 'utf8', env });
const runStep = (name, cwd, extra = {}) => spawnSync('bash', ['--noprofile', '--norc', '-e', '-o', 'pipefail', '-c',
    stepRun(stepBlock(job, name))], { cwd, encoding: 'utf8', env: { ...env, ...extra } });

test('別的流程先推了 data：接在對方後面重推，兩邊的資料都留著', { skip }, async () => {
    await withTwoWriters(async ({ origin, data, other }) => {
        await commit(other, 'imports-us/2026-12-18.json', '{}\n', '美股');
        git(other, 'push', '-q', 'origin', 'data');
        await commit(data, 'imports/2026-12-18.json', '{}\n', '行情快取');

        const run = push(data);
        assert.equal(run.status, 0, run.stderr);
        assert.deepEqual(git(origin, 'log', '--format=%s', 'data').split('\n'), ['行情快取', '美股', 'seed']);
        assert.match(git(origin, 'ls-tree', '-r', '--name-only', 'data'), /imports-us\/2026-12-18\.json[\s\S]*imports\/2026-12-18\.json|imports\/2026-12-18\.json[\s\S]*imports-us\/2026-12-18\.json/);
    });
});

test('兩邊改到同一個檔案：停下回報，遠端保持對方的內容，本機沒有卡在 rebase', { skip }, async () => {
    await withTwoWriters(async ({ origin, data, other }) => {
        await commit(other, 'imports/2026-12-18.json', '{"from":"other"}\n', '對方');
        git(other, 'push', '-q', 'origin', 'data');
        await commit(data, 'imports/2026-12-18.json', '{"from":"mine"}\n', '自己');

        const run = push(data);
        assert.equal(run.status, 1);
        assert.match(run.stderr, /::error::data 分支有其他流程改了同一個檔案/);
        assert.equal(git(origin, 'show', 'data:imports/2026-12-18.json'), '{"from":"other"}');
        assert.equal(git(data, 'log', '-1', '--format=%s'), '自己');
        assert.equal(git(data, 'status', '--porcelain'), '');
    });
});

test('工作目錄還有沒提交的修改時仍能接上遠端，修改也還在', { skip }, async () => {
    await withTwoWriters(async ({ origin, data, other }) => {
        await commit(other, 'imports-us/a.json', '{}\n', '美股');
        git(other, 'push', '-q', 'origin', 'data');
        await commit(data, 'imports/a.json', '{}\n', '行情快取');
        await writeFile(join(data, 'STATUS.md'), '還沒提交\n');

        const run = push(data);
        assert.equal(run.status, 0, run.stderr);
        assert.equal(await readFile(join(data, 'STATUS.md'), 'utf8'), '還沒提交\n');
        assert.equal(git(origin, 'show', 'data:STATUS.md'), 'seed');
    });
});

test('遠端一直拒絕：試滿次數後失敗，而且從不強制推送', { skip }, async () => {
    await withTwoWriters(async ({ origin, data }) => {
        const hook = join(origin, 'hooks/pre-receive');
        await writeFile(hook, '#!/bin/sh\nexit 1\n');
        await chmod(hook, 0o755);
        await commit(data, 'imports/a.json', '{}\n', '行情快取');

        const run = push(data);
        assert.equal(run.status, 1);
        assert.match(run.stderr, /連續 5 次推送失敗/);
        assert.equal(git(origin, 'log', '--format=%s', 'data'), 'seed');
    });
    const source = await readFile(join(root, 'scripts/push-data-branch.sh'), 'utf8');
    assert.doesNotMatch(source, /push[^\n]*(--force|\s-f\b|\+HEAD)/);
});

test('workflow 的「保存行情快取」在別的流程搶先時仍能保存', { skip }, async () => {
    await withTwoWriters(async ({ origin, data, other }) => {
        await commit(other, 'imports-us/a.json', '{}\n', '美股');
        git(other, 'push', '-q', 'origin', 'data');
        await mkdir(join(data, 'imports'));
        await writeFile(join(data, 'imports/2026-12-18.json'), '{}\n');
        await writeFile(join(data, 'market-calendar.json'), '{}\n');

        // macOS 的 xargs 沒有 -r；GitHub 的 Linux 有。這裡只驗證推送，不驗證 xargs。
        const run = runStep('保存行情快取', data);
        assert.equal(run.status, 0, run.stderr + run.stdout);
        assert.match(git(origin, 'log', '-1', '--format=%s', 'data'), /^行情快取 /);
        assert.equal(git(origin, 'show', 'data:imports-us/a.json'), '{}');
    });
});

test('workflow 的「保存狀態」推不上去只給警告，不讓整輪變紅', { skip }, async () => {
    await withTwoWriters(async ({ origin, data }) => {
        const hook = join(origin, 'hooks/pre-receive');
        await writeFile(hook, '#!/bin/sh\nexit 1\n');
        await chmod(hook, 0o755);
        await writeFile(join(data, 'STATUS.md'), '新狀態\n');

        const run = runStep('保存狀態', data);
        assert.equal(run.status, 0, run.stderr);
        assert.match(run.stdout, /::warning::STATUS\.md 沒有推上 data 分支/);
    });
});

test('每日快照不再有沒重試的 git push', () => {
    assert.doesNotMatch(daily, /^\s*git push\b/m);
    assert.equal(daily.match(/push-data-branch\.sh/g).length, 3);
});
