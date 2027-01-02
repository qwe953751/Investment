#!/usr/bin/env node
// 在自己帳號的所有 GitHub repo 裡找做過的功能。
// 不用 GitHub 程式碼搜尋：它沒有索引到每個 repo，查不到時也不會說漏了誰。
// 做法是在本機保留每個 repo 預設分支的淺層鏡像，直接 git grep。只讀取，不會改到任何專案。
//
// 用法：node reuse.mjs 登入 login auth session（--all 列出完整結果）
import { execFile } from 'node:child_process';
import { existsSync, mkdirSync, readFileSync, renameSync, rmSync, writeFileSync } from 'node:fs';
import { homedir } from 'node:os';
import { join } from 'node:path';
import { promisify } from 'node:util';
import { OWNER, requireMine } from './owner.mjs';

const run = promisify(execFile);
const CACHE = process.env.REUSE_CACHE || join(homedir(), '.cache', 'reuse-search');
const REF = 'refs/heads/reuse';
// skill 副本、套件鎖定檔與建置產物會洗版；skill 正本（Investment/Skill）仍會搜尋。
const SKIP = ['.claude/skills/**', '.agents/skills/**', '**/node_modules/**', '**/dist/**', '**/*.min.js',
  '**/package-lock.json', '**/*.lock', '**/*.svg', '**/*.csv'].map((p) => `:(exclude,glob)${p}`);

const argv = requireMine(process.argv.slice(2));
const all = argv.includes('--all');
const TOP = all ? { 程式: 8, 測試: 3, 文件: 3 } : { 程式: 5, 測試: 2 };

const git = (args, options = {}) =>
  run('git', ['-c', 'credential.helper=', '-c', 'credential.helper=!gh auth git-credential', ...args], {
    maxBuffer: 1 << 28, timeout: 90_000, ...options, env: { ...process.env, GIT_TERMINAL_PROMPT: '0', LC_ALL: 'C' },
  });
const firstLine = (error) => String(error.stderr || error.message).trim().split('\n').pop().slice(0, 160);

async function pool(items, size, task) {
  const results = [];
  let next = 0;
  await Promise.all(Array.from({ length: Math.min(size, items.length) }, async () => {
    while (next < items.length) {
      const i = next++;
      results[i] = await task(items[i]);
    }
  }));
  return results;
}

const fail = (message) => { console.error(message); process.exit(2); };

const terms = [...new Set(argv.filter((t) => t !== '--all').map((t) => t.trim()).filter(Boolean))];
if (!terms.length || terms.some((t) => t.startsWith('--'))) fail('用法：node reuse.mjs <關鍵詞…>（--all 列出完整結果）');

const warnings = [];
async function listRepos() {
  const file = join(CACHE, 'repos.json');
  try {
    const { stdout } = await run('gh', ['repo', 'list', OWNER, '--source', '--no-archived', '--limit', '1000', '--json',
      'name,nameWithOwner,description,isEmpty,pushedAt'], { maxBuffer: 1 << 26, timeout: 30_000 });
    const repos = JSON.parse(stdout).filter((r) => !r.isEmpty);
    const login = (await run('gh', ['api', 'user', '--jq', '.login'], { timeout: 30_000 })).stdout.trim();
    if (login.toLowerCase() !== OWNER) warnings.push(`gh 目前登入的是其他帳號，${OWNER} 的私人 repo 查不到`);
    const temp = `${file}.${process.pid}`;
    writeFileSync(temp, JSON.stringify(repos));
    renameSync(temp, file);
    return { repos, online: true };
  } catch (error) {
    if (!existsSync(file)) {
      console.error(`無法取得 repo 清單，本機也沒有先前的鏡像，這次沒有搜尋任何專案。\n原因：${firstLine(error)}`);
      process.exit(1);
    }
    warnings.push(`連不到 GitHub，改用上次的鏡像，可能不是最新版（${firstLine(error)}）`);
    return { repos: JSON.parse(readFileSync(file, 'utf8')), online: false };
  }
}

async function sync(repo, online) {
  const dir = join(CACHE, `${repo.name}.git`);
  const stamp = join(dir, 'reuse-pushed-at');
  const ready = existsSync(stamp);
  if (ready && (!online || readFileSync(stamp, 'utf8') === repo.pushedAt)) return { ...repo, dir };
  if (!online) return { ...repo, error: '離線，而且本機沒有鏡像' };
  const url = `https://github.com/${repo.nameWithOwner}.git`;
  try {
    if (ready) {
      await git(['-C', dir, 'fetch', '-q', '--depth', '1', url, `+HEAD:${REF}`]);
      writeFileSync(stamp, repo.pushedAt);
    } else {
      // 先下載到暫存目錄再改名，中斷時不會留下半套鏡像。
      const temp = `${dir}.${process.pid}.tmp`;
      try {
        await git(['init', '-q', '--bare', temp]);
        await git(['-C', temp, 'fetch', '-q', '--depth', '1', url, `+HEAD:${REF}`]);
        writeFileSync(join(temp, 'reuse-pushed-at'), repo.pushedAt);
        if (!existsSync(dir)) renameSync(temp, dir);
      } finally {
        rmSync(temp, { recursive: true, force: true });
      }
    }
    return { ...repo, dir };
  } catch (error) {
    if (existsSync(stamp)) {
      warnings.push(`${repo.name} 更新失敗，用的是舊鏡像（${firstLine(error)}）`);
      return { ...repo, dir };
    }
    return { ...repo, error: firstLine(error) };
  }
}

const kindOf = (path) =>
  /(^|\/)(tests?|__tests__|spec)\/|\.(test|spec)\.|Tests?\.cs$/i.test(path) ? '測試'
    : /\.(md|mdx|txt|html?)$/i.test(path) && !/(^|\/)src\//.test(path) ? '文件' : '程式';

async function search(repo) {
  const files = new Map();
  const hit = (path) => files.get(path) ?? files.set(path, { path, terms: new Set(), named: new Set() }).get(path);
  const list = (await git(['-C', repo.dir, 'ls-tree', '-r', '-z', '--name-only', REF])).stdout.split('\0').filter(Boolean);
  await pool(terms, 4, async (term) => {
    try {
      const { stdout } = await git(['-C', repo.dir, 'grep', '-l', '-z', '-I', '-i', '-F', '-e', term, REF, '--', '.', ...SKIP]);
      for (const entry of stdout.split('\0')) if (entry) hit(entry.slice(REF.length + 1)).terms.add(term);
    } catch (error) {
      if (error.code !== 1) throw error; // 1＝沒有符合
    }
  });
  const skipped = /^\.(claude|agents)\/skills\/|(^|\/)(node_modules|dist)\/|\.(svg|csv|lock|png|jpe?g|webp|ico|gif|woff2?)$/i;
  for (const path of list) {
    if (skipped.test(path)) continue;
    for (const term of terms) {
      if (!path.toLowerCase().includes(term.toLowerCase())) continue;
      hit(path).named.add(term);
      hit(path).terms.add(term);
    }
  }
  return { ...repo, total: list.length, files: [...files.values()] };
}

mkdirSync(CACHE, { recursive: true });
const { repos, online } = await listRepos();
const synced = await pool(repos, 6, (repo) => sync(repo, online));
const searched = await pool(synced, 4, async (repo) => {
  if (repo.error) return repo;
  try {
    return await search(repo);
  } catch (error) {
    return { ...repo, error: firstLine(error) };
  }
});

const ok = searched.filter((r) => !r.error);
const totalFiles = ok.reduce((sum, r) => sum + r.total, 0);
const everyFile = ok.flatMap((r) => r.files);
// 少見的詞比到處都有的詞更能指出功能在哪裡。
const weight = Object.fromEntries(terms.map((t) => [t, Math.log(1 + totalFiles / (1 + everyFile.filter((f) => f.terms.has(t)).length))]));
for (const file of everyFile) {
  file.score = [...file.terms].reduce((sum, t) => sum + weight[t] * (file.named.has(t) ? 2 : 1), 0);
}

console.log(`搜尋詞：${terms.join('、')}`);
console.log(`涵蓋：${ok.length}/${repos.length} 個 repo${all ? `（${ok.map((r) => r.name).join('、')}）` : ''}，只含預設分支`);
for (const r of searched.filter((x) => x.error)) console.log(`⚠️ 沒有搜尋到 ${r.name}：${r.error}`);
for (const w of warnings) console.log(`⚠️ ${w}`);
const missing = terms.filter((t) => !everyFile.some((f) => f.terms.has(t)));
if (missing.length) console.log(`完全沒有出現：${missing.join('、')}`);

const ranked = ok.filter((r) => r.files.length)
  .map((r) => ({ ...r, best: Math.max(...r.files.map((f) => f.score)) }))
  .sort((a, b) => b.best - a.best);
if (!ranked.length) console.log('\n沒有任何檔案符合。換同義詞再查一次，仍沒有才算沒做過。');
// 明顯比較不符合的 repo 只留一行，但一定會列出來，不默默省略。
const strong = all ? ranked : ranked.filter((r, i) => i < 3 && r.best >= ranked[0].best * 0.5);
for (const r of strong) {
  console.log(`\n## ${r.name}（${r.pushedAt.slice(0, 10)}）`);
  for (const [kind, limit] of Object.entries(TOP)) {
    const files = r.files.filter((f) => kindOf(f.path) === kind).sort((a, b) => b.score - a.score || a.path.localeCompare(b.path));
    if (!files.length) continue;
    console.log(`${kind} ${files.length} 個`);
    for (const f of files.slice(0, limit)) console.log(`  ${f.path}  ← ${[...f.terms].join('、')}`);
  }
}
const weak = ranked.filter((r) => !strong.includes(r));
if (weak.length) console.log(`\n較不符合：${weak.map((r) => `${r.name}（${r.files.length} 個檔）`).join('、')}，加 --all 看完整結果`);
if (ranked.length) console.log(`讀檔：git -C "${join(CACHE, '<repo>.git')}" show reuse:<路徑>`);
process.exitCode = searched.some((r) => r.error) ? 3 : 0;
