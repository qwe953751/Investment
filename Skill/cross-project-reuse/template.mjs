#!/usr/bin/env node
// 已清理好的功能模板。
//   node template.mjs                            印出重用規則與模板清單
//   node template.mjs add <模板> [參數=值…]       複製到目前資料夾，並印出要接的步驟
import { existsSync, mkdirSync, readdirSync, readFileSync, realpathSync, writeFileSync } from 'node:fs';
import { dirname, join, relative } from 'node:path';
import { fileURLToPath } from 'node:url';
import { requireMine } from './owner.mjs';

const here = dirname(fileURLToPath(import.meta.url));
const HOME = join(here, 'templates');
const names = readdirSync(HOME, { withFileTypes: true }).filter((d) => d.isDirectory()).map((d) => d.name).sort();
const info = (name) => JSON.parse(readFileSync(join(HOME, name, 'template.json'), 'utf8'));
const fail = (message) => { console.error(message); process.exit(2); };
const [action, name, ...pairs] = requireMine(process.argv.slice(2));

if (!action) {
  console.log(`${readFileSync(join(here, 'rule.md'), 'utf8').replaceAll('{{DIR}}', here.replaceAll('\\', '/')).trim()}\n\n模板：`);
  for (const n of names) {
    const t = info(n);
    console.log(`${n}：${t.summary}${Object.entries(t.params ?? {}).map(([k, hint]) => `；參數 ${k}=（${hint}）`).join('')}`);
  }
  process.exit(0);
}
if (action !== 'add') fail('用法：node template.mjs｜node template.mjs add <模板> [參數=值…]');
if (!names.includes(name)) fail(`沒有模板「${name ?? ''}」。現有：${names.join('、')}`);

const template = info(name);
const values = Object.fromEntries(pairs.map((p) => [p.slice(0, p.indexOf('=')), p.slice(p.indexOf('=') + 1)]));
for (const key of Object.keys(values)) if (!template.params?.[key]) fail(`沒有參數「${key}」`);
for (const [key, hint] of Object.entries(template.params ?? {})) {
  if (!values[key]) fail(`缺少參數 ${key}=（${hint}）`);
  if (!/^[a-z][a-z0-9_]{0,30}$/.test(values[key])) fail(`參數 ${key} 只能用英文小寫、數字與底線`);
}
const stamp = new Date().toISOString().replace(/\D/g, '').slice(0, 14);
const fill = (text) => Object.entries(values).reduce((t, [k, v]) => t.replaceAll(`__${k.toUpperCase()}__`, v), text.replaceAll('__TIMESTAMP__', stamp));

const from = join(HOME, name, 'files');
const root = realpathSync(process.cwd());
const files = readdirSync(from, { recursive: true, withFileTypes: true }).filter((d) => d.isFile())
  .map((d) => relative(from, join(d.parentPath, d.name))).sort().map((path) => ({ path, target: fill(path) }));
const taken = files.filter((f) => existsSync(join(root, f.target)));
if (taken.length) fail(`已存在，不覆蓋：${taken.map((f) => f.target).join('、')}（沒有寫入任何檔案）`);
for (const f of files) {
  mkdirSync(dirname(join(root, f.target)), { recursive: true });
  writeFileSync(join(root, f.target), fill(readFileSync(join(from, f.path), 'utf8')), { flag: 'wx' });
}
console.log(`已加入 ${name}（來源 ${template.source}）：\n${files.map((f) => `  ${f.target}`).join('\n')}`);
if (template.packages) console.log(`需要的套件：${template.packages.join('、')}`);
console.log(`接下來：\n${template.next.map((s, i) => `  ${i + 1}. ${fill(s)}`).join('\n')}`);
