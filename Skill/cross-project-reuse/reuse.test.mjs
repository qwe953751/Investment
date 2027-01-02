import assert from 'node:assert/strict';
import { spawnSync } from 'node:child_process';
import { appendFileSync, mkdirSync, mkdtempSync, readdirSync, readFileSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { dirname, join } from 'node:path';
import { test } from 'node:test';
import { fileURLToPath } from 'node:url';
import { isMine } from './owner.mjs';

const here = dirname(fileURLToPath(import.meta.url));
const temp = () => mkdtempSync(join(tmpdir(), 'reuse-'));
const project = (remote) => {
  const cwd = temp();
  const init = spawnSync('git', ['init', '-q'], { cwd, encoding: 'utf8' });
  assert.equal(init.status, 0, init.stderr);
  if (remote) {
    const add = spawnSync('git', ['remote', 'add', 'origin', remote], { cwd, encoding: 'utf8' });
    assert.equal(add.status, 0, add.stderr);
  }
  return cwd;
};
const MINE = 'https://github.com/qwe953751/demo.git';
const run = (script, args, options = {}) => spawnSync(process.execPath, [join(here, script), ...args], { encoding: 'utf8', ...options });
const home = (dir) => ({ env: { ...process.env, HOME: dir, USERPROFILE: dir } });

for (const name of readdirSync(join(here, 'templates'))) {
  test(`模板 ${name}：可加入、沒有殘留佔位字、不覆蓋既有檔案`, () => {
    const cwd = project(MINE);
    const { params = {} } = JSON.parse(readFileSync(join(here, 'templates', name, 'template.json'), 'utf8'));
    const args = ['add', name, ...Object.keys(params).map((k) => `${k}=demo_`)];
    const first = run('template.mjs', args, { cwd });
    assert.equal(first.status, 0, first.stderr);
    assert.doesNotMatch(first.stdout, /__[A-Z]+__/);
    const files = readdirSync(cwd, { recursive: true, withFileTypes: true }).filter((d) => d.isFile() && !d.parentPath.includes('.git'));
    assert.ok(files.length > 0);
    for (const f of files) {
      assert.doesNotMatch(f.name, /__[A-Z]+__/);
      assert.doesNotMatch(readFileSync(join(f.parentPath, f.name), 'utf8'), /__[A-Z]+__/);
    }
    assert.equal(run('template.mjs', args, { cwd }).status, 2);
  });
}

test('模板參數拒絕不合法的值', () => {
  assert.equal(run('template.mjs', ['add', 'supabase-member-login', "prefix=a';drop"], { cwd: project(MINE) }).status, 2);
});

test('只認得自己帳號的遠端網址', () => {
  for (const url of [MINE, 'https://github.com/QWE953751/x', 'https://u@github.com/qwe953751/x.git', 'git@github.com:qwe953751/x.git', 'ssh://git@github.com/qwe953751/x.git', 'git@github-personal:qwe953751/x.git']) assert.ok(isMine(url), url);
  for (const url of ['https://github.com/company/x.git', 'https://github.com/qwe953751-corp/x.git', 'https://git.company.com/qwe953751/x.git', 'git@git.company.com:qwe953751/x.git', 'https://intranet/qwe953751/x.git', 'https://github.com/company/qwe953751', 'https://dev.azure.com/company/qwe953751/_git/x', 'C:/work/x', '']) assert.ok(!isMine(url), url);
});

test('別人的專案一律拒絕，沒有遠端要先確認', () => {
  const company = project('https://github.com/company/x.git');
  for (const script of ['template.mjs', 'reuse.mjs']) {
    for (const extra of [[], ['--personal']]) {
      const r = run(script, ['login', ...extra], { cwd: company });
      assert.equal(r.status, 3);
      assert.doesNotMatch(r.stdout, /supabase|AestheticMedicine|Outfit/);
    }
    assert.equal(run(script, ['login'], { cwd: project() }).status, 4);
  }
  assert.equal(run('template.mjs', ['add', 'photo-picker', '--personal'], { cwd: company }).status, 3);
  assert.equal(run('template.mjs', ['--personal'], { cwd: project() }).status, 0);
  assert.equal(run('template.mjs', [], { cwd: temp() }).status, 4);
});

test('只要方案時模板檢查會列出候選，並保留專案檔案', () => {
  const cwd = project(MINE);
  const mine = run('template.mjs', [], { cwd });
  assert.equal(mine.status, 0, mine.stderr);
  assert.match(mine.stdout, /重用檢查/);
  assert.match(mine.stdout, /photo-picker/);
  assert.match(mine.stdout, /只要方案時不要執行 `add`/);
  assert.doesNotMatch(mine.stdout, /\{\{DIR\}\}/);
  assert.deepEqual(readdirSync(cwd), ['.git']);
});

test('Git 無法執行或讀取失敗時會回報錯誤，--personal 也不能放行', () => {
  const cwd = project(MINE);
  const emptyPath = temp();
  const env = Object.fromEntries(Object.entries(process.env).filter(([key]) => key.toLowerCase() !== 'path'));
  const unavailableGit = { cwd, env: { ...env, PATH: emptyPath } };

  const brokenRemote = project(MINE);
  appendFileSync(join(brokenRemote, '.git/config'), '\n[broken\n');
  for (const options of [unavailableGit, { cwd: brokenRemote }]) {
    for (const script of ['template.mjs', 'reuse.mjs']) {
      for (const args of [[], ['--personal']]) {
        const result = run(script, args, options);
        assert.equal(result.status, 5, result.stderr);
        assert.equal(result.stdout, '');
        assert.match(result.stderr, /無法檢查 Git 遠端/);
        assert.doesNotMatch(result.stderr, /這是個人專案嗎？/);
      }
    }
  }
});

test('安裝保留原有內容，重複執行不會重複加入', () => {
  const dir = temp();
  mkdirSync(join(dir, '.codex'));
  writeFileSync(join(dir, '.codex/AGENTS.md'), '# 我的規則\n');
  assert.equal(run('install.mjs', [], home(dir)).status, 0);
  const once = readFileSync(join(dir, '.codex/AGENTS.md'), 'utf8');
  assert.match(once, /^# 我的規則\n/);
  assert.match(once, /只討論做法、只要方案或先給實作計畫時，也要在回覆方案前做這項檢查/);
  assert.doesNotMatch(once, /\{\{DIR\}\}/);
  assert.match(run('install.mjs', [], home(dir)).stdout, /已是最新/);
  assert.equal(readFileSync(join(dir, '.codex/AGENTS.md'), 'utf8'), once);
  assert.match(readFileSync(join(dir, '.claude/CLAUDE.md'), 'utf8'), /template\.mjs/);
});

test('標記不完整時不修改任何檔案', () => {
  const dir = temp();
  mkdirSync(join(dir, '.codex'));
  const broken = '<!-- cross-project-reuse:start -->\n舊內容\n';
  writeFileSync(join(dir, '.codex/AGENTS.md'), broken);
  assert.equal(run('install.mjs', [], home(dir)).status, 1);
  assert.equal(readFileSync(join(dir, '.codex/AGENTS.md'), 'utf8'), broken);
  assert.ok(!readdirSync(dir).includes('.claude'));
});
