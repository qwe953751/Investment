#!/usr/bin/env node
// 把跨專案重用的一句話指引裝進這台電腦的 Claude 與 Codex 全域指令。可重複執行；只改標記之間的內容。
import { existsSync, mkdirSync, readFileSync, writeFileSync } from 'node:fs';
import { homedir } from 'node:os';
import { dirname, join } from 'node:path';
import { fileURLToPath } from 'node:url';

const START = '<!-- cross-project-reuse:start -->';
const END = '<!-- cross-project-reuse:end -->';
const here = dirname(fileURLToPath(import.meta.url)).replaceAll('\\', '/');
const rule = readFileSync(join(here, 'pointer.md'), 'utf8').replaceAll('{{DIR}}', here).trim();
const block = `${START}\n${rule}\n${END}`;

const targets = ['.claude/CLAUDE.md', '.codex/AGENTS.md'].map((p) => join(homedir(), p));
const plan = targets.map((file) => {
  const old = existsSync(file) ? readFileSync(file, 'utf8') : '';
  const from = old.indexOf(START);
  const to = old.indexOf(END);
  if ((from < 0) !== (to < 0) || to < from) {
    console.error(`${file} 的標記不完整，沒有修改任何檔案。請先手動修好。`);
    process.exit(1);
  }
  const next = from < 0 ? `${old.trimEnd()}${old.trim() ? '\n\n' : ''}${block}\n` : old.slice(0, from) + block + old.slice(to + END.length);
  return { file, old, next };
});
for (const { file, old, next } of plan) {
  mkdirSync(dirname(file), { recursive: true });
  if (next !== old) writeFileSync(file, next);
  console.log(`${next === old ? '已是最新' : '已更新'}：${file}`);
}
console.log('開新的 session 才會生效。');
